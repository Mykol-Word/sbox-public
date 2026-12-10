using System.IO;
using System.Security.Cryptography;

namespace Sandbox;

/// <summary>
/// A texture made from open data: its compressed form's path, what it's made from as text that changes when that does
/// (hashes, factors), and how it's made, compressed or (false) as RGBA8, null if it can't be.
/// </summary>
internal sealed record OpenTexture( string Compiled, string Source, Func<bool, Ktx2Texture> Make );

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
	/// An image as a texture of a kind.
	/// </summary>
	/// <param name="image">What the compressed texture is named after (<see cref="CompiledPath"/>).</param>
	/// <param name="bytes">The encoded image: PNG, JPEG and the rest the engine decodes.</param>
	/// <param name="kind">What its texels are, which picks the format.</param>
	public static OpenTexture OfImage( string image, byte[] bytes, TextureKind kind )
	{
		return new OpenTexture( CompiledPath( image, kind ), Hash( bytes ), compress => EncodeImage( bytes, kind, compress ) );
	}

	/// <summary>
	/// An image as a texture of a kind (<see cref="OfImage"/>), loaded.
	/// </summary>
	public static Texture Load( BaseFileSystem fileSystem, string image, byte[] bytes, TextureKind kind ) => Load( fileSystem, OfImage( image, bytes, kind ) );

	/// <summary>
	/// A texture made from open data: its compressed form if that was made from the same source, else one made now,
	/// compressed and kept if there's a cache, else uncompressed.
	/// </summary>
	/// <param name="fileSystem">Where to look for a compressed texture already made.</param>
	/// <param name="texture">What it is and how it's made.</param>
	public static Texture Load( BaseFileSystem fileSystem, OpenTexture texture )
	{
		var source = Versioned( texture.Source );

		var loaded = ReadCompiled( fileSystem, texture.Compiled, source );
		if ( loaded is not null ) return loaded;

		var compress = Cache is not null;
		var file = texture.Make( compress );
		if ( file is null ) return null;

		if ( compress ) Keep( texture.Compiled, file, source );

		return TextureLoader.Ktx2.Create( file, texture.Compiled );
	}

	/// <summary>
	/// Makes a texture's compressed form ahead of its being drawn (publishing ships it), unless one made from the same
	/// source is there. Off the main thread is fine: nothing is uploaded. True if it made it; false without a cache.
	/// </summary>
	public static bool Prepare( BaseFileSystem fileSystem, OpenTexture texture )
	{
		if ( Cache is null ) return false;

		var source = Versioned( texture.Source );
		if ( IsCurrent( fileSystem, texture.Compiled, source ) ) return false;

		var file = texture.Make( true );
		if ( file is null ) return false;

		Keep( texture.Compiled, file, source );
		return true;
	}

	static string Versioned( string source ) => $"{EncodingVersion}:{source}";

	static void Keep( string path, Ktx2Texture file, string source )
	{
		file.Values["KTXwriter"] = "s&box";
		file.Values[SourceKey] = source;
		Write( path, file );
	}

	public static string Hash( byte[] bytes ) => Convert.ToHexString( SHA256.HashData( bytes ) );

	static Texture ReadCompiled( BaseFileSystem fileSystem, string path, string source )
	{
		var file = ReadFile( fileSystem, path, source );
		if ( file is null ) return null;

		return TextureLoader.Ktx2.Create( file, path );
	}

	static bool IsCurrent( BaseFileSystem fileSystem, string path, string source ) => ReadFile( fileSystem, path, source ) is not null;

	/// <summary>
	/// The compressed texture at a path if it was made from this source, else null.
	/// </summary>
	static Ktx2Texture ReadFile( BaseFileSystem fileSystem, string path, string source )
	{
		if ( !fileSystem.FileExists( path ) ) return null;

		try
		{
			var file = Ktx2Texture.Read( fileSystem.ReadAllBytes( path ) );
			if ( !file.Values.TryGetValue( SourceKey, out var madeFrom ) || madeFrom != source ) return null;

			return file;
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
