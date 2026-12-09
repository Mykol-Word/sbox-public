using System.IO;
using System.Security.Cryptography;

namespace Sandbox;

/// <summary>
/// Textures made from open data (an image, or several packed together), compressed once by <see cref="TextureEncoder"/>
/// into a .ktx2 and used again while what they're made from is the same (a hash of it is kept in the .ktx2). The editor
/// writes them to the project's transient files; elsewhere a shipped one is used, or else one made uncompressed.
/// </summary>
internal static class OpenTextures
{
	/// <summary>
	/// The key/value entry a compressed texture keeps what it was made from in, with the version of the encoding.
	/// </summary>
	const string SourceKey = "sbox.source";

	/// <summary>
	/// Goes up when the encoding changes, so textures made the old way are made again.
	/// </summary>
	const int EncodingVersion = 1;

	/// <summary>
	/// Where compressed textures are written: the project's transient files in the editor, none elsewhere.
	/// </summary>
	public static BaseFileSystem Cache { get; set; }

	/// <summary>
	/// An image's compressed texture's path: what it's made from (an image, or an image's owner and index) and its format.
	/// </summary>
	public static string CompiledPath( string image, TextureKind kind )
	{
		var format = kind switch
		{
			TextureKind.Normal => "bc5",
			TextureKind.Mask => "bc4",
			_ => "bc7",
		};

		return $"{image}.{format}.ktx2";
	}

	/// <summary>
	/// An image as a texture of a kind (<see cref="Load(BaseFileSystem, string, string, Func{bool, Ktx2Texture})"/>).
	/// </summary>
	/// <param name="fileSystem">Where to look for a compressed texture already made.</param>
	/// <param name="image">What the compressed texture is named after (<see cref="CompiledPath"/>).</param>
	/// <param name="bytes">The encoded image: PNG, JPEG and the rest the engine decodes.</param>
	/// <param name="kind">What its texels are, which picks the format.</param>
	public static Texture Load( BaseFileSystem fileSystem, string image, byte[] bytes, TextureKind kind )
	{
		return Load( fileSystem, CompiledPath( image, kind ), Hash( bytes ), compress => EncodeImage( bytes, kind, compress ) );
	}

	/// <summary>
	/// A texture made from open data: the one at <paramref name="compiled"/> if it was made from the same
	/// <paramref name="source"/>, else one made now, compressed and kept if there's a cache, else uncompressed.
	/// </summary>
	/// <param name="fileSystem">Where to look for a compressed texture already made.</param>
	/// <param name="compiled">Its path, in the cache and wherever it ships.</param>
	/// <param name="source">What it's made from, as text that changes when that does (hashes, factors).</param>
	/// <param name="make">Makes it, compressed or (false) as RGBA8; null if it can't.</param>
	public static Texture Load( BaseFileSystem fileSystem, string compiled, string source, Func<bool, Ktx2Texture> make )
	{
		source = $"{EncodingVersion}:{source}";

		var texture = ReadCompiled( fileSystem, compiled, source );
		if ( texture is not null ) return texture;

		var compress = Cache is not null;
		var file = make( compress );
		if ( file is null ) return null;

		if ( compress )
		{
			file.Values["KTXwriter"] = "s&box";
			file.Values[SourceKey] = source;
			Write( compiled, file );
		}

		return TextureLoader.Ktx2.Create( file, compiled );
	}

	public static string Hash( byte[] bytes ) => Convert.ToHexString( SHA256.HashData( bytes ) );

	static Texture ReadCompiled( BaseFileSystem fileSystem, string path, string source )
	{
		if ( !fileSystem.FileExists( path ) ) return null;

		try
		{
			var file = Ktx2Texture.Read( fileSystem.ReadAllBytes( path ) );
			if ( !file.Values.TryGetValue( SourceKey, out var madeFrom ) || madeFrom != source ) return null;

			return TextureLoader.Ktx2.Create( file, path );
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IOException )
		{
			return null;
		}
	}

	/// <summary>
	/// An image as a texture of a kind: in the kind's compressed format, or RGBA8.
	/// </summary>
	static Ktx2Texture EncodeImage( byte[] bytes, TextureKind kind, bool compress )
	{
		using var bitmap = Bitmap.CreateFromBytes( bytes );
		if ( bitmap is null || !bitmap.IsValid ) return null;

		var format = compress ? TextureEncoder.FormatOf( kind ) : Ktx2Format.Rgba8;
		return TextureEncoder.Encode( bitmap.GetPixels32(), bitmap.Width, bitmap.Height, kind, format );
	}

	static void Write( string path, Ktx2Texture file )
	{
		var folder = Path.GetDirectoryName( path );
		if ( !string.IsNullOrEmpty( folder ) ) Cache.CreateDirectory( folder );

		Cache.WriteAllBytes( path, file.Write() );
	}
}
