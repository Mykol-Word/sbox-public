using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Sandbox;

/// <summary>
/// A 2D texture in KTX 2.0 (https://registry.khronos.org/KTX/specs/2.0/ktxspec.v2.html): its texel format, size, mips
/// and key/value data. Mips are kept as they're stored, texels or 4x4 blocks; no supercompression.
/// </summary>
internal sealed class Ktx2Texture
{
	static ReadOnlySpan<byte> Identifier => [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

	/// <summary>
	/// The identifier, the header and the index: where the level index starts.
	/// </summary>
	const int HeaderBytes = 80;

	/// <summary>
	/// A level index entry: the level's offset, length, and length before supercompression.
	/// </summary>
	const int LevelBytes = 24;

	public Ktx2Format Format { get; init; }
	public int Width { get; init; }
	public int Height { get; init; }

	/// <summary>
	/// Each mip level's texels or blocks, the largest first.
	/// </summary>
	public List<byte[]> Mips { get; init; } = [];

	/// <summary>
	/// The key/value data, as UTF-8 strings.
	/// </summary>
	public Dictionary<string, string> Values { get; init; } = [];

	/// <summary>
	/// The file: header, level index, data format descriptor, key/value data, then the mips, smallest first, each aligned
	/// to its block size.
	/// </summary>
	public byte[] Write()
	{
		CheckMips();

		var descriptor = Descriptor( Format );
		var keyValues = KeyValueData( Values );

		var dfdOffset = HeaderBytes + LevelBytes * Mips.Count;
		var kvdOffset = dfdOffset + descriptor.Length;
		long end = kvdOffset + keyValues.Length;

		// Block sizes are 4, 8 or 16 bytes, so the larger of it and 4 is their least common multiple
		var alignment = Math.Max( Format.BlockBytes(), 4 );
		var offsets = new long[Mips.Count];

		for ( var mip = Mips.Count - 1; mip >= 0; mip-- )
		{
			end = (end + alignment - 1) / alignment * alignment;
			offsets[mip] = end;
			end += Mips[mip].Length;
		}

		var file = new byte[end];
		var span = file.AsSpan();

		Identifier.CopyTo( span );
		WriteUInt32( span, 12, (uint)Format );
		WriteUInt32( span, 16, 1 ); // type size: 1 for block formats and 8-bit channels
		WriteUInt32( span, 20, (uint)Width );
		WriteUInt32( span, 24, (uint)Height );
		WriteUInt32( span, 36, 1 ); // faces; depth and layers stay 0 for a 2D texture
		WriteUInt32( span, 40, (uint)Mips.Count );
		WriteUInt32( span, 48, (uint)dfdOffset );
		WriteUInt32( span, 52, (uint)descriptor.Length );
		// With no key/value data its offset is 0 too
		WriteUInt32( span, 56, keyValues.Length == 0 ? 0u : (uint)kvdOffset );
		WriteUInt32( span, 60, (uint)keyValues.Length );

		for ( var mip = 0; mip < Mips.Count; mip++ )
		{
			var entry = HeaderBytes + LevelBytes * mip;
			BinaryPrimitives.WriteUInt64LittleEndian( span[entry..], (ulong)offsets[mip] );
			BinaryPrimitives.WriteUInt64LittleEndian( span[(entry + 8)..], (ulong)Mips[mip].Length );
			BinaryPrimitives.WriteUInt64LittleEndian( span[(entry + 16)..], (ulong)Mips[mip].Length );

			Mips[mip].CopyTo( span[(int)offsets[mip]..] );
		}

		descriptor.CopyTo( span[dfdOffset..] );
		keyValues.CopyTo( span[kvdOffset..] );

		return file;
	}

	/// <summary>
	/// A KTX 2.0 file of a 2D texture in a format this reads, without supercompression.
	/// </summary>
	public static Ktx2Texture Read( ReadOnlySpan<byte> data )
	{
		if ( data.Length < HeaderBytes || !data.StartsWith( Identifier ) ) throw new InvalidDataException( "Not a KTX 2.0 file" );

		var format = (Ktx2Format)ReadUInt32( data, 12 );
		if ( !format.IsKnown() ) throw new NotSupportedException( $"KTX2 format {(uint)format} (a Vulkan format number) isn't read" );

		var width = ReadUInt32( data, 20 );
		var height = ReadUInt32( data, 24 );
		if ( width == 0 || height == 0 || width > 65536 || height > 65536 ) throw new NotSupportedException( $"KTX2 texture is {width}x{height}: only 2D textures are read" );

		if ( ReadUInt32( data, 28 ) > 1 || ReadUInt32( data, 32 ) > 1 || ReadUInt32( data, 36 ) != 1 )
			throw new NotSupportedException( "KTX2 volume, array or cube texture: only 2D textures are read" );

		if ( ReadUInt32( data, 44 ) != 0 ) throw new NotSupportedException( "KTX2 supercompression isn't read" );

		// No levels means the reader makes the mips: the file has the first
		var levels = (int)Math.Max( ReadUInt32( data, 40 ), 1 );
		if ( levels > 17 || HeaderBytes + LevelBytes * levels > data.Length ) throw new InvalidDataException( "KTX2 level index runs past the file's end" );

		var texture = new Ktx2Texture { Format = format, Width = (int)width, Height = (int)height };

		for ( var mip = 0; mip < levels; mip++ )
		{
			var entry = HeaderBytes + LevelBytes * mip;
			var offset = BinaryPrimitives.ReadUInt64LittleEndian( data[entry..] );
			var length = BinaryPrimitives.ReadUInt64LittleEndian( data[(entry + 8)..] );

			if ( length != (ulong)format.MipBytes( texture.Width, texture.Height, mip ) ) throw new InvalidDataException( $"KTX2 level {mip} is {length} bytes, not its size's" );
			if ( offset > (ulong)data.Length || length > (ulong)data.Length - offset ) throw new InvalidDataException( $"KTX2 level {mip} runs past the file's end" );

			texture.Mips.Add( data.Slice( (int)offset, (int)length ).ToArray() );
		}

		var kvdOffset = ReadUInt32( data, 56 );
		var kvdLength = ReadUInt32( data, 60 );
		if ( kvdOffset > data.Length || kvdLength > data.Length - kvdOffset ) throw new InvalidDataException( "KTX2 key/value data runs past the file's end" );

		ReadKeyValues( data.Slice( (int)kvdOffset, (int)kvdLength ), texture.Values );

		return texture;
	}

	void CheckMips()
	{
		if ( Width <= 0 || Height <= 0 ) throw new InvalidOperationException( $"KTX2 texture is {Width}x{Height}" );
		if ( Mips.Count == 0 ) throw new InvalidOperationException( "KTX2 texture has no mips" );

		for ( var mip = 0; mip < Mips.Count; mip++ )
		{
			var expected = Format.MipBytes( Width, Height, mip );
			if ( Mips[mip].Length != expected ) throw new InvalidOperationException( $"KTX2 mip {mip} is {Mips[mip].Length} bytes, not {expected}" );
		}
	}

	/// <summary>
	/// A channel's bits in a texel or block, for the data format descriptor.
	/// </summary>
	readonly record struct Sample( int BitOffset, int BitLength, byte Channel, uint Upper );

	/// <summary>
	/// The channel number's flag for samples stored linearly in an sRGB format: its alpha.
	/// </summary>
	const byte Linear = 0x10;

	/// <summary>
	/// The data format descriptor (Khronos Data Format 1.3): its total size, then one basic block, a sample per channel the
	/// format stores. Primaries are BT.709, alpha straight.
	/// </summary>
	static byte[] Descriptor( Ktx2Format format )
	{
		var samples = Samples( format );
		var blockLength = 24 + 16 * samples.Length;

		var dfd = new byte[4 + blockLength];
		var span = dfd.AsSpan();

		WriteUInt32( span, 0, (uint)dfd.Length );
		WriteUInt32( span, 8, 2u | (uint)blockLength << 16 ); // version 2; vendor and type before it are Khronos' basic, 0

		span[12] = ColorModel( format );
		span[13] = 1; // BT.709
		span[14] = format.IsSrgb() ? (byte)2 : (byte)1;

		// The block's size less one, across and down
		span[16] = (byte)(format.BlockSize() - 1);
		span[17] = (byte)(format.BlockSize() - 1);
		span[20] = (byte)format.BlockBytes();

		for ( var i = 0; i < samples.Length; i++ )
		{
			var at = 28 + 16 * i;
			BinaryPrimitives.WriteUInt16LittleEndian( span[at..], (ushort)samples[i].BitOffset );
			span[at + 2] = (byte)(samples[i].BitLength - 1);
			span[at + 3] = samples[i].Channel;
			WriteUInt32( span, at + 12, samples[i].Upper );
		}

		return dfd;
	}

	static byte ColorModel( Ktx2Format format ) => format switch
	{
		Ktx2Format.Bc1 or Ktx2Format.Bc1Srgb => 128,
		Ktx2Format.Bc3 or Ktx2Format.Bc3Srgb => 130,
		Ktx2Format.Bc4 => 131,
		Ktx2Format.Bc5 => 132,
		Ktx2Format.Bc7 or Ktx2Format.Bc7Srgb => 134,
		_ => 1, // RGBSDA
	};

	static Sample[] Samples( Ktx2Format format )
	{
		var alpha = format.IsSrgb() ? (byte)(15 | Linear) : (byte)15;

		return format switch
		{
			Ktx2Format.Rgba8 or Ktx2Format.Rgba8Srgb => [new( 0, 8, 0, 255 ), new( 8, 8, 1, 255 ), new( 16, 8, 2, 255 ), new( 24, 8, alpha, 255 )],
			Ktx2Format.Bc3 or Ktx2Format.Bc3Srgb => [new( 0, 64, alpha, uint.MaxValue ), new( 64, 64, 0, uint.MaxValue )],
			Ktx2Format.Bc5 => [new( 0, 64, 0, uint.MaxValue ), new( 64, 64, 1, uint.MaxValue )],
			Ktx2Format.Bc7 or Ktx2Format.Bc7Srgb => [new( 0, 128, 0, uint.MaxValue )],
			_ => [new( 0, 64, 0, uint.MaxValue )], // BC1, BC4
		};
	}

	/// <summary>
	/// Each pair as its length, then the key and the value, each ending in a 0, then padding to 4 bytes; sorted by key.
	/// </summary>
	static byte[] KeyValueData( Dictionary<string, string> values )
	{
		var keys = new List<string>( values.Keys );
		keys.Sort( StringComparer.Ordinal );

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );

		foreach ( var key in keys )
		{
			var pair = Encoding.UTF8.GetBytes( $"{key}\0{values[key]}\0" );
			writer.Write( (uint)pair.Length );
			writer.Write( pair );
			writer.Write( new byte[(4 - pair.Length % 4) % 4] );
		}

		writer.Flush();
		return stream.ToArray();
	}

	static void ReadKeyValues( ReadOnlySpan<byte> data, Dictionary<string, string> values )
	{
		var at = 0;
		while ( at + 4 <= data.Length )
		{
			var length = ReadUInt32( data, at );
			if ( length > data.Length - at - 4 ) throw new InvalidDataException( "KTX2 key/value pair runs past its data" );

			var pair = data.Slice( at + 4, (int)length );
			var end = pair.IndexOf( (byte)0 );
			if ( end < 0 ) throw new InvalidDataException( "KTX2 key has no end" );

			var value = pair[(end + 1)..];
			if ( value.Length > 0 && value[^1] == 0 ) value = value[..^1];

			values[Encoding.UTF8.GetString( pair[..end] )] = Encoding.UTF8.GetString( value );
			at += 4 + (int)(length + 3) / 4 * 4;
		}
	}

	static uint ReadUInt32( ReadOnlySpan<byte> data, int at ) => BinaryPrimitives.ReadUInt32LittleEndian( data[at..] );

	static void WriteUInt32( Span<byte> data, int at, uint value ) => BinaryPrimitives.WriteUInt32LittleEndian( data[at..], value );
}
