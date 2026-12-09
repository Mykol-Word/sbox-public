using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// A glTF 2.0 asset read from a .gltf (JSON, its buffers in files beside it or in data URIs) or a .glb (the JSON and its
/// buffer in one binary file), with its accessors read as numbers.
/// </summary>
internal sealed class GltfFile
{
	const uint BinaryMagic = 0x46546C67; // glTF
	const uint JsonChunk = 0x4E4F534A; // JSON
	const uint BinaryChunk = 0x004E4942; // BIN

	static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

	public GltfDocument Document { get; }

	readonly byte[][] buffers;
	readonly Func<string, byte[]> readFile;

	GltfFile( GltfDocument document, byte[][] buffers, Func<string, byte[]> readFile )
	{
		Document = document;
		this.buffers = buffers;
		this.readFile = readFile;
	}

	/// <param name="data">The .gltf or .glb file.</param>
	/// <param name="readFile">Reads a file the asset names, by its path relative to the asset.</param>
	public static GltfFile Read( byte[] data, Func<string, byte[]> readFile )
	{
		var document = ReadDocument( data, out var binaryChunk );

		if ( document.ExtensionsRequired.Count > 0 )
			throw new NotSupportedException( $"glTF needs extensions this reader doesn't have: {string.Join( ", ", document.ExtensionsRequired )}" );

		var buffers = new byte[document.Buffers.Count][];
		for ( var i = 0; i < buffers.Length; i++ )
		{
			var uri = document.Buffers[i].Uri;
			buffers[i] = uri is null ? binaryChunk : ReadUri( uri, readFile );

			if ( buffers[i] is null ) throw new InvalidDataException( $"glTF buffer {i} has no data" );
		}

		return new GltfFile( document, buffers, readFile );
	}

	/// <summary>
	/// The JSON document alone, without its buffers read: what the asset names.
	/// </summary>
	public static GltfDocument ReadDocument( byte[] data ) => ReadDocument( data, out _ );

	static GltfDocument ReadDocument( byte[] data, out byte[] binaryChunk )
	{
		var json = data;
		binaryChunk = null;

		if ( data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian( data ) == BinaryMagic )
			json = ReadChunks( data, out binaryChunk );

		return JsonSerializer.Deserialize<GltfDocument>( json, JsonOptions ) ?? throw new InvalidDataException( "glTF has no JSON document" );
	}

	/// <summary>
	/// A .glb: a header, then chunks, the JSON first and its buffer after. Returns the JSON.
	/// </summary>
	static byte[] ReadChunks( byte[] data, out byte[] binary )
	{
		if ( data.Length < 12 ) throw new InvalidDataException( "glTF binary header is cut short" );

		var version = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( 4 ) );
		if ( version != 2 ) throw new InvalidDataException( $"glTF binary version {version}: only 2 is supported" );

		byte[] json = null;
		binary = null;

		var offset = 12;
		while ( offset + 8 <= data.Length )
		{
			var length = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( offset ) );
			var type = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( offset + 4 ) );
			if ( length > data.Length - offset - 8 ) throw new InvalidDataException( "glTF binary chunk runs past the file's end" );

			var chunk = data.AsSpan( offset + 8, (int)length ).ToArray();

			if ( type == JsonChunk ) json = chunk;
			else if ( type == BinaryChunk ) binary = chunk;

			offset += 8 + (int)length;
		}

		return json ?? throw new InvalidDataException( "glTF binary has no JSON chunk" );
	}

	/// <summary>
	/// A data URI's bytes (base64), or a file's, relative to the asset.
	/// </summary>
	static byte[] ReadUri( string uri, Func<string, byte[]> readFile )
	{
		if ( uri.StartsWith( "data:", StringComparison.OrdinalIgnoreCase ) )
		{
			var comma = uri.IndexOf( ',' );
			if ( comma < 0 || !uri[..comma].EndsWith( ";base64", StringComparison.OrdinalIgnoreCase ) )
				throw new NotSupportedException( "glTF data URIs must be base64" );

			return Convert.FromBase64String( uri[(comma + 1)..] );
		}

		return readFile( Uri.UnescapeDataString( uri ) );
	}

	/// <summary>
	/// An image's encoded bytes (PNG or JPEG), from its buffer view or its URI.
	/// </summary>
	public byte[] ReadImage( int index )
	{
		var image = Document.Images[index];
		if ( image.BufferView is not { } viewIndex ) return ReadUri( image.Uri, readFile );

		var view = Document.BufferViews[viewIndex];
		return buffers[view.Buffer].AsSpan( view.ByteOffset, view.ByteLength ).ToArray();
	}

	/// <summary>
	/// An accessor's elements as floats, each element's components in a row (x y z for a VEC3). Normalized integers
	/// become 0..1 (-1..1 when signed); other integers keep their value.
	/// </summary>
	public float[] ReadFloats( int index, out int components )
	{
		var accessor = Document.Accessors[index];
		components = ComponentCount( accessor.Type );

		var values = new float[accessor.Count * components];
		if ( accessor.Sparse is not null ) throw new NotSupportedException( $"glTF accessor {index} is sparse" );
		if ( accessor.BufferView is null ) return values;

		var size = ComponentSize( accessor.ComponentType );
		var (data, start, stride) = Elements( accessor, components * size );

		for ( var i = 0; i < accessor.Count; i++ )
		{
			for ( var c = 0; c < components; c++ )
			{
				var bytes = data.AsSpan( start + i * stride + c * size, size );
				values[i * components + c] = ReadFloat( bytes, accessor.ComponentType, accessor.Normalized );
			}
		}

		return values;
	}

	/// <summary>
	/// An accessor of unsigned integers, such as a primitive's indices.
	/// </summary>
	public int[] ReadIntegers( int index )
	{
		var accessor = Document.Accessors[index];
		if ( ComponentCount( accessor.Type ) != 1 ) throw new InvalidDataException( $"glTF accessor {index} isn't a list of numbers" );

		var values = new int[accessor.Count];
		if ( accessor.Sparse is not null ) throw new NotSupportedException( $"glTF accessor {index} is sparse" );
		if ( accessor.BufferView is null ) return values;

		var size = ComponentSize( accessor.ComponentType );
		var (data, start, stride) = Elements( accessor, size );

		for ( var i = 0; i < accessor.Count; i++ )
		{
			var bytes = data.AsSpan( start + i * stride, size );
			values[i] = ReadInteger( bytes, accessor.ComponentType );
		}

		return values;
	}

	/// <summary>
	/// Where an accessor's elements are: its buffer, the first one's offset, and the bytes from one to the next.
	/// </summary>
	(byte[] Data, int Start, int Stride) Elements( GltfAccessor accessor, int elementSize )
	{
		var view = Document.BufferViews[accessor.BufferView.Value];
		var stride = view.ByteStride ?? elementSize;

		return (buffers[view.Buffer], view.ByteOffset + accessor.ByteOffset, stride);
	}

	static float ReadFloat( ReadOnlySpan<byte> bytes, int componentType, bool normalized )
	{
		switch ( componentType )
		{
			case GltfComponentType.Float:
				return BinaryPrimitives.ReadSingleLittleEndian( bytes );

			case GltfComponentType.UnsignedByte:
				return normalized ? bytes[0] / 255f : bytes[0];

			case GltfComponentType.Byte:
				var signedByte = (sbyte)bytes[0];
				return normalized ? MathF.Max( signedByte / 127f, -1f ) : signedByte;

			case GltfComponentType.UnsignedShort:
				var unsignedShort = BinaryPrimitives.ReadUInt16LittleEndian( bytes );
				return normalized ? unsignedShort / 65535f : unsignedShort;

			case GltfComponentType.Short:
				var signedShort = BinaryPrimitives.ReadInt16LittleEndian( bytes );
				return normalized ? MathF.Max( signedShort / 32767f, -1f ) : signedShort;

			case GltfComponentType.UnsignedInt:
				return BinaryPrimitives.ReadUInt32LittleEndian( bytes );

			default:
				throw new InvalidDataException( $"Unknown glTF component type {componentType}" );
		}
	}

	static int ReadInteger( ReadOnlySpan<byte> bytes, int componentType )
	{
		switch ( componentType )
		{
			case GltfComponentType.UnsignedByte:
				return bytes[0];

			case GltfComponentType.UnsignedShort:
				return BinaryPrimitives.ReadUInt16LittleEndian( bytes );

			case GltfComponentType.UnsignedInt:
				return checked((int)BinaryPrimitives.ReadUInt32LittleEndian( bytes ));

			default:
				throw new InvalidDataException( $"glTF integers must be unsigned byte, short or int, not component type {componentType}" );
		}
	}

	static int ComponentSize( int componentType )
	{
		switch ( componentType )
		{
			case GltfComponentType.Byte:
			case GltfComponentType.UnsignedByte:
				return 1;

			case GltfComponentType.Short:
			case GltfComponentType.UnsignedShort:
				return 2;

			case GltfComponentType.UnsignedInt:
			case GltfComponentType.Float:
				return 4;

			default:
				throw new InvalidDataException( $"Unknown glTF component type {componentType}" );
		}
	}

	static int ComponentCount( string type )
	{
		switch ( type )
		{
			case "SCALAR": return 1;
			case "VEC2": return 2;
			case "VEC3": return 3;
			case "VEC4": return 4;
			case "MAT2": return 4;
			case "MAT3": return 9;
			case "MAT4": return 16;
			default: throw new InvalidDataException( $"Unknown glTF accessor type '{type}'" );
		}
	}
}
