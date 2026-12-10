using System.IO;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// A .pbrmat file: glTF's material properties under glTF's names, images by path relative to the file. Everything is
/// optional, with glTF's defaults (white, metallic and rough, opaque, one-sided).
/// </summary>
internal sealed class PbrMaterialFile
{
	public string BaseColorTexture { get; set; }

	/// <summary>
	/// Linear RGBA.
	/// </summary>
	public float[] BaseColorFactor { get; set; }

	/// <summary>
	/// Roughness in green, metalness in blue.
	/// </summary>
	public string MetallicRoughnessTexture { get; set; }
	public float MetallicFactor { get; set; } = 1;
	public float RoughnessFactor { get; set; } = 1;

	/// <summary>
	/// A tangent-space normal map, green pointing up the texture.
	/// </summary>
	public string NormalTexture { get; set; }
	public float NormalScale { get; set; } = 1;

	/// <summary>
	/// Occlusion in red.
	/// </summary>
	public string OcclusionTexture { get; set; }
	public float OcclusionStrength { get; set; } = 1;

	public string EmissiveTexture { get; set; }

	/// <summary>
	/// Linear RGB.
	/// </summary>
	public float[] EmissiveFactor { get; set; }
	public float EmissiveStrength { get; set; } = 1;

	/// <summary>
	/// OPAQUE, MASK or BLEND.
	/// </summary>
	public string AlphaMode { get; set; } = "OPAQUE";
	public float AlphaCutoff { get; set; } = 0.5f;
	public bool DoubleSided { get; set; }
}

/// <summary>
/// Materials from .pbrmat files (<see cref="PbrMaterialFile"/>), built by <see cref="PbrMaterials"/>. Each is kept by path;
/// when the file or an image it names changes, the same material takes the new values, so whatever draws with it updates.
/// </summary>
internal static class PbrMaterialFiles
{
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		AllowTrailingCommas = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
	};

	/// <summary>
	/// A material as loaded, and the images its file names (whether they're there or not).
	/// </summary>
	sealed record Loaded( Material Material, List<string> Images );

	static readonly Dictionary<string, Loaded> loaded = new( StringComparer.OrdinalIgnoreCase );

	public static bool IsPbrMaterial( string path ) => Path.GetExtension( path ).Equals( ".pbrmat", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// The material in a .pbrmat file, or null if there's no such file or it can't be read.
	/// </summary>
	public static Material Load( string path, BaseFileSystem fileSystem )
	{
		ThreadSafe.AssertIsMainThread();

		path = Resource.FixPath( path );
		if ( loaded.TryGetValue( path, out var known ) ) return known.Material;

		if ( Read( path, fileSystem, out var images ) is not { } pbr ) return null;

		var material = PbrMaterials.Create( fileSystem, pbr );
		loaded[path] = new Loaded( material, images );
		return material;
	}

	/// <summary>
	/// After a file changes: the loaded materials made from it, a .pbrmat or an image one names, take their file's values
	/// again.
	/// </summary>
	public static void Hotload( BaseFileSystem fileSystem, string path )
	{
		path = Resource.FixPath( path );

		var changed = new List<string>();
		foreach ( var (file, known) in loaded )
		{
			if ( file == path || known.Images.Contains( path ) ) changed.Add( file );
		}

		foreach ( var file in changed )
		{
			if ( Read( file, fileSystem, out var images ) is not { } pbr ) continue;

			var material = loaded[file].Material;
			PbrMaterials.Apply( material, fileSystem, pbr );
			loaded[file] = new Loaded( material, images );
		}
	}

	/// <summary>
	/// Makes the compressed textures a .pbrmat's images make ahead of its being loaded, so publishing ships them. Off the main
	/// thread is fine. The number made.
	/// </summary>
	public static int PrepareTextures( string path, BaseFileSystem fileSystem )
	{
		if ( Read( Resource.FixPath( path ), fileSystem, out _ ) is not { } pbr ) return 0;

		var made = 0;
		foreach ( var texture in PbrTextures.Textures( pbr ) )
		{
			if ( OpenTextures.Prepare( fileSystem, texture ) ) made++;
		}

		return made;
	}

	/// <summary>
	/// What a .pbrmat file describes, its images read from the file system when they're needed, and the images it names
	/// (as paths) in <paramref name="images"/>. Null if it can't be read.
	/// </summary>
	internal static PbrMaterial Read( string path, BaseFileSystem fileSystem, out List<string> images )
	{
		images = [];

		PbrMaterialFile file;
		try
		{
			file = JsonSerializer.Deserialize<PbrMaterialFile>( fileSystem.ReadAllBytes( path ), JsonOptions );
		}
		catch ( Exception e ) when ( e is JsonException or IOException )
		{
			Log.Warning( $"Couldn't load the material {path}: {e.Message}" );
			return null;
		}

		return file is null ? null : Describe( file, path, fileSystem, images );
	}

	/// <summary>
	/// A file's description with its images named by their paths (relative to the file).
	/// </summary>
	internal static PbrMaterial Describe( PbrMaterialFile file, string path, BaseFileSystem fileSystem, List<string> images )
	{
		var folder = Path.GetDirectoryName( path ) ?? "";

		PbrImage Image( string relative )
		{
			if ( string.IsNullOrWhiteSpace( relative ) ) return null;

			var image = GltfModels.Collapse( $"{folder}/{relative}" );
			images.Add( image );

			return new PbrImage( image, () => ReadImage( fileSystem, path, image ) );
		}

		return new PbrMaterial
		{
			Name = path,
			BaseColor = Image( file.BaseColorTexture ),
			BaseColorFactor = file.BaseColorFactor is { Length: 4 } c ? new Color( c[0], c[1], c[2], c[3] ) : Color.White,
			MetallicRoughness = Image( file.MetallicRoughnessTexture ),
			MetallicFactor = file.MetallicFactor,
			RoughnessFactor = file.RoughnessFactor,
			Normal = Image( file.NormalTexture ),
			NormalScale = file.NormalScale,
			Occlusion = Image( file.OcclusionTexture ),
			OcclusionStrength = file.OcclusionStrength,
			Emissive = Image( file.EmissiveTexture ),
			EmissiveFactor = file.EmissiveFactor is { Length: 3 } e ? new Color( e[0], e[1], e[2] ) : Color.Black,
			EmissiveStrength = file.EmissiveStrength,
			AlphaMode = PbrMaterials.AlphaModeOf( file.AlphaMode ),
			AlphaCutoff = file.AlphaCutoff,
			DoubleSided = file.DoubleSided,
		};
	}

	/// <summary>
	/// An image a .pbrmat names, or null if it isn't there: the material draws as if it named none.
	/// </summary>
	static byte[] ReadImage( BaseFileSystem fileSystem, string material, string image )
	{
		if ( fileSystem is null ) return null;

		if ( !fileSystem.FileExists( image ) )
		{
			Log.Warning( $"{material} names {image}, which isn't there" );
			return null;
		}

		return fileSystem.ReadAllBytes( image ).ToArray();
	}

	/// <summary>
	/// A file's description, its images named but not read: what it would make, to list.
	/// </summary>
	internal static PbrMaterial Describe( byte[] json, string path )
	{
		var file = JsonSerializer.Deserialize<PbrMaterialFile>( json, JsonOptions );
		return file is null ? null : Describe( file, path, null, [] );
	}
}
