using System.IO;
using System.Security.Cryptography;

namespace Sandbox;

/// <summary>
/// Images that open-format resources draw with, compressed once by <see cref="TextureEncoder"/> into a .ktx2 named after
/// the image and its format, and used again while the image is the same (its hash is kept in the .ktx2). The editor writes
/// them to the project's transient files; elsewhere a shipped one is used, or else the image as it is.
/// </summary>
internal static class OpenTextures
{
	/// <summary>
	/// The key/value entry a compressed texture keeps its image's hash in, with the version of the encoding that made it.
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
	/// The compressed texture's path: what it's made from (an image, or an image's owner and index) and its format.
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
	/// An image as a texture: its compressed texture if there's one made from these bytes, else one made now if there's a
	/// cache to keep it in, else the image decoded as it is.
	/// </summary>
	/// <param name="fileSystem">Where to look for a compressed texture already made.</param>
	/// <param name="image">What the compressed texture is named after (<see cref="CompiledPath"/>).</param>
	/// <param name="bytes">The encoded image: PNG, JPEG and the rest the engine decodes.</param>
	/// <param name="kind">What its texels are, which picks the format.</param>
	public static Texture Load( BaseFileSystem fileSystem, string image, byte[] bytes, TextureKind kind )
	{
		var compiled = CompiledPath( image, kind );
		var source = $"{EncodingVersion}:{Convert.ToHexString( SHA256.HashData( bytes ) )}";

		var texture = ReadCompiled( fileSystem, compiled, source );
		if ( texture is not null ) return texture;

		if ( Cache is not null && Encode( bytes, kind, source ) is { } file )
		{
			Write( compiled, file );
			return TextureLoader.Ktx2.Create( file, compiled );
		}

		using var stream = new MemoryStream( bytes );
		return TextureLoader.Image.Load( stream, image );
	}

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

	static Ktx2Texture Encode( byte[] bytes, TextureKind kind, string source )
	{
		using var bitmap = Bitmap.CreateFromBytes( bytes );
		if ( bitmap is null || !bitmap.IsValid ) return null;

		var file = TextureEncoder.Encode( bitmap.GetPixels32(), bitmap.Width, bitmap.Height, kind );
		file.Values["KTXwriter"] = "s&box";
		file.Values[SourceKey] = source;
		return file;
	}

	static void Write( string path, Ktx2Texture file )
	{
		var folder = Path.GetDirectoryName( path );
		if ( !string.IsNullOrEmpty( folder ) ) Cache.CreateDirectory( folder );

		Cache.WriteAllBytes( path, file.Write() );
	}
}
