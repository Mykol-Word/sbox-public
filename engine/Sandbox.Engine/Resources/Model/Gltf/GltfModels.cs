using System.IO;
using Matrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;

namespace Sandbox;

/// <summary>
/// Models read from glTF files (.glb, .gltf) and built with <see cref="ModelBuilder"/>: no compile, no compiled file.
/// Each is kept by path and read again once its file changes.
/// </summary>
internal static partial class GltfModels
{
	/// <summary>
	/// glTF is in metres, s&amp;box in inches.
	/// </summary>
	const float UnitsPerMetre = 39.3701f;

	/// <summary>
	/// What a primitive whose material names no material of the game's draws with.
	/// </summary>
	const string DefaultMaterial = "materials/default.vmat";

	/// <summary>
	/// A model as loaded: its file's size and write time then, and the files beside it that it read (buffers, images).
	/// </summary>
	sealed record Loaded( long Size, DateTime Time, Model Model, List<string> Reads );

	static readonly Dictionary<string, Loaded> loaded = new( StringComparer.OrdinalIgnoreCase );

	public static bool IsGltf( string path )
	{
		var extension = Path.GetExtension( path );
		return extension.Equals( ".glb", StringComparison.OrdinalIgnoreCase ) || extension.Equals( ".gltf", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>
	/// The model in a glTF file, or null if there's no such file or it can't be read.
	/// </summary>
	public static Model Load( string path, BaseFileSystem fileSystem )
	{
		ThreadSafe.AssertIsMainThread();

		path = Resource.FixPath( path );
		if ( !fileSystem.FileExists( path ) ) return null;

		var size = fileSystem.FileSize( path );
		var time = fileSystem.GetLastWriteTime( path );
		if ( loaded.TryGetValue( path, out var known ) && known.Size == size && known.Time == time ) return known.Model;

		Model model;
		var reads = new List<string>();
		try
		{
			var folder = Path.GetDirectoryName( path ) ?? "";
			byte[] ReadBeside( string relative )
			{
				var beside = Collapse( $"{folder}/{relative}" );
				reads.Add( beside );
				return fileSystem.ReadAllBytes( beside ).ToArray();
			}

			var file = GltfFile.Read( fileSystem.ReadAllBytes( path ).ToArray(), ReadBeside );
			model = Build( file, path );
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IOException or System.Text.Json.JsonException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
			Log.Warning( $"Couldn't load the model {path}: {e.Message}" );
			return null;
		}

		loaded[path] = new Loaded( size, time, model, reads );
		return model;
	}

	/// <summary>
	/// After a file changes: the loaded models made from it, a glTF file or a file one read beside it, are read again, and
	/// the components using an old model are given the new one.
	/// </summary>
	public static void Hotload( BaseFileSystem fileSystem, string path )
	{
		path = Resource.FixPath( path );

		foreach ( var gltf in LoadedFrom( path ) )
		{
			var old = loaded[gltf];

			// A file it read beside it changed: read again though the glTF file is as it was
			if ( gltf != path ) loaded.Remove( gltf );

			var model = Load( gltf, fileSystem );
			if ( model is null )
			{
				loaded[gltf] = old;
				continue;
			}

			if ( model != old.Model ) Replace( old.Model, model );
		}
	}

	/// <summary>
	/// The glTF files whose loaded models were made from a file: itself, or the files they read beside them.
	/// </summary>
	static List<string> LoadedFrom( string path )
	{
		var models = new List<string>();

		foreach ( var (gltf, known) in loaded )
		{
			if ( gltf == path || known.Reads.Contains( path ) ) models.Add( gltf );
		}

		return models;
	}

	/// <summary>
	/// A built model isn't changed after, so a new one takes the old one's place, in every scene the editor's included.
	/// </summary>
	static void Replace( Model old, Model model )
	{
		foreach ( var scene in Scene.AllLive )
		{
			using var scope = scene.Push();

			var components = scene.Components.GetAll<IHasModel>( FindMode.EverythingInSelfAndDescendants ).ToArray();
			foreach ( var component in components )
			{
				if ( component.Model == old ) component.Model = model;
			}
		}
	}

	static Model Build( GltfFile file, string path )
	{
		// Mass from the collision's volume and density, as a vmdl that sets none
		var builder = Model.Builder.WithName( path ).WithMass( 0 );
		var materials = new Dictionary<int, Material>();

		var nodes = MeshNodes( file.Document );
		var skin = SkinOf( file.Document, nodes );
		var skeleton = skin is null ? null : AddBones( builder, file, skin );

		foreach ( var (node, nodeWorld) in nodes )
		{
			// A skinned mesh is placed by its joints, not its node
			var skinned = node.Skin is not null;
			var world = skinned ? Matrix4x4.Identity : nodeWorld;

			var mesh = file.Document.Meshes[node.Mesh.Value];
			var purpose = PurposeOf( node.Name, mesh.Name );

			foreach ( var primitive in mesh.Primitives )
			{
				switch ( purpose )
				{
					case Purpose.CollisionHull:
						builder.AddCollisionHull( ReadPositions( file, primitive, world ) );
						break;

					case Purpose.CollisionMesh:
						var positions = ReadPositions( file, primitive, world );
						builder.AddCollisionMesh( positions, [.. ReadIndices( file, primitive, positions.Count )] );
						break;

					default:
						var material = MaterialOf( file, path, primitive.Material, materials );
						builder.AddMesh( BuildMesh( file, primitive, world, material, skinned ? skeleton.BoneOfJoint : null ) );
						break;
				}
			}
		}

		if ( skeleton is not null ) AddAnimations( builder, file, skeleton );

		return builder.Create();
	}

	/// <summary>
	/// What a node's mesh is for. glTF has no collision of its own, so it's named: a node or mesh whose name ends in
	/// <c>_collision</c> is convex hulls (one per primitive), in <c>_collision_mesh</c> a triangle mesh (static only).
	/// Neither is drawn.
	/// </summary>
	enum Purpose { Draw, CollisionHull, CollisionMesh }

	static Purpose PurposeOf( params string[] names )
	{
		foreach ( var name in names )
		{
			if ( name is null ) continue;
			if ( name.EndsWith( "_collision", StringComparison.OrdinalIgnoreCase ) ) return Purpose.CollisionHull;
			if ( name.EndsWith( "_collision_mesh", StringComparison.OrdinalIgnoreCase ) ) return Purpose.CollisionMesh;
		}

		return Purpose.Draw;
	}

	/// <summary>
	/// The nodes with a mesh in the scene the asset shows, in the file's order (depth first), each with its transform into
	/// the model's space.
	/// </summary>
	internal static List<(GltfNode Node, Matrix4x4 World)> MeshNodes( GltfDocument document )
	{
		var found = new List<(GltfNode, Matrix4x4)>();
		var pending = new Stack<(int Node, Matrix4x4 Parent)>();
		var visited = new HashSet<int>();

		// Pushed last to first, so they're taken first to last
		var roots = SceneRoots( document ).ToList();
		for ( var i = roots.Count - 1; i >= 0; i-- )
		{
			pending.Push( (roots[i], Matrix4x4.Identity) );
		}

		while ( pending.TryPop( out var next ) )
		{
			if ( !visited.Add( next.Node ) )
				throw new InvalidDataException( $"glTF node {next.Node} has more than one parent" );

			var node = document.Nodes[next.Node];

			// Row vectors: a node's transform comes first, then its parent's
			var world = LocalMatrix( node ) * next.Parent;
			if ( node.Mesh is not null ) found.Add( (node, world) );

			for ( var i = node.Children.Count - 1; i >= 0; i-- )
			{
				pending.Push( (node.Children[i], world) );
			}
		}

		return found;
	}

	/// <summary>
	/// The root nodes of the scene the asset shows, or, with no scenes, every node that isn't another's child.
	/// </summary>
	static IEnumerable<int> SceneRoots( GltfDocument document )
	{
		if ( document.Scenes.Count > 0 ) return document.Scenes[document.Scene ?? 0].Nodes;

		var children = new HashSet<int>();
		foreach ( var node in document.Nodes )
		{
			children.UnionWith( node.Children );
		}

		return Enumerable.Range( 0, document.Nodes.Count ).Where( x => !children.Contains( x ) );
	}

	/// <summary>
	/// A node's transform for row vectors. A glTF matrix is column-major, which read in order is that already.
	/// </summary>
	static Matrix4x4 LocalMatrix( GltfNode node )
	{
		if ( node.Matrix is { Length: 16 } m )
			return new Matrix4x4( m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15] );

		var local = Matrix4x4.Identity;
		if ( node.Scale is { Length: 3 } scale ) local *= Matrix4x4.CreateScale( scale[0], scale[1], scale[2] );
		if ( node.Rotation is { Length: 4 } rotation ) local *= Matrix4x4.CreateFromQuaternion( new NumericsQuaternion( rotation[0], rotation[1], rotation[2], rotation[3] ) );
		if ( node.Translation is { Length: 3 } translation ) local *= Matrix4x4.CreateTranslation( translation[0], translation[1], translation[2] );

		return local;
	}

	/// <summary>
	/// The game's material a glTF material names (a path, or a name under materials/), else the glTF material itself
	/// (<see cref="PbrMaterials"/>). A primitive with no material draws with the default one.
	/// </summary>
	static Material MaterialOf( GltfFile file, string path, int? index, Dictionary<int, Material> materials )
	{
		var key = index ?? -1;
		if ( materials.TryGetValue( key, out var known ) ) return known;

		var material = Material.Load( DefaultMaterial );
		if ( index is { } i )
		{
			material = FindMaterial( file.Document.Materials[i].Name );
			material ??= PbrMaterials.Create( FileSystem.Mounted, PbrOf( file.Document, path, i, file.ReadImage ) );
		}

		materials[key] = material;
		return material;
	}

	/// <summary>
	/// A glTF material as a <see cref="PbrMaterial"/>, its images read when they're needed. glTF's defaults where it says
	/// nothing (white, metallic and rough).
	/// </summary>
	internal static PbrMaterial PbrOf( GltfDocument document, string path, int index, Func<int, byte[]> readImage )
	{
		var gltf = document.Materials[index];
		var pbr = gltf.PbrMetallicRoughness;

		PbrImage Image( GltfTextureInfo info )
		{
			if ( ImageOf( document, info ) is not { } image ) return null;

			return new PbrImage( ImagePath( document, path, image ), () => readImage( image ) );
		}

		return new PbrMaterial
		{
			Name = $"{path}.material{index}",
			BaseColor = Image( pbr?.BaseColorTexture ),
			BaseColorFactor = pbr?.BaseColorFactor is { Length: 4 } c ? new Color( c[0], c[1], c[2], c[3] ) : Color.White,
			MetallicRoughness = Image( pbr?.MetallicRoughnessTexture ),
			MetallicFactor = pbr?.MetallicFactor ?? 1,
			RoughnessFactor = pbr?.RoughnessFactor ?? 1,
			Normal = Image( gltf.NormalTexture ),
			NormalScale = gltf.NormalTexture?.Scale ?? 1,
			Occlusion = Image( gltf.OcclusionTexture ),
			OcclusionStrength = gltf.OcclusionTexture?.Strength ?? 1,
			Emissive = Image( gltf.EmissiveTexture ),
			EmissiveFactor = gltf.EmissiveFactor is { Length: 3 } e ? new Color( e[0], e[1], e[2] ) : Color.Black,
			EmissiveStrength = gltf.Extensions?.EmissiveStrength?.EmissiveStrength ?? 1,
			AlphaMode = PbrMaterials.AlphaModeOf( gltf.AlphaMode ),
			AlphaCutoff = gltf.AlphaCutoff,
			DoubleSided = gltf.DoubleSided,
		};
	}


	/// <summary>
	/// The image a texture reference shows, or null for none, or one the file doesn't have.
	/// </summary>
	internal static int? ImageOf( GltfDocument document, GltfTextureInfo info )
	{
		if ( info is null || info.Index < 0 || info.Index >= document.Textures.Count ) return null;
		if ( document.Textures[info.Index]?.Source is not { } image ) return null;
		if ( image < 0 || image >= document.Images.Count ) return null;

		return image;
	}

	/// <summary>
	/// What an image's compressed texture is named after: its file, which the glTF at <paramref name="path"/> names
	/// relative to itself, or the glTF and the image's index for one inside it.
	/// </summary>
	internal static string ImagePath( GltfDocument document, string path, int image )
	{
		var uri = document.Images[image].Uri;
		if ( string.IsNullOrEmpty( uri ) || uri.Contains( ':' ) ) return $"{path}.image{image}";

		var folder = Path.GetDirectoryName( path ) ?? "";
		return Collapse( $"{folder}/{Uri.UnescapeDataString( uri )}" );
	}

	/// <summary>
	/// A relative path with its "." and ".." steps taken, lowercase with forward slashes, as the engine names files.
	/// </summary>
	internal static string Collapse( string path )
	{
		var parts = new List<string>();

		foreach ( var part in path.Replace( '\\', '/' ).Split( '/' ) )
		{
			if ( part is "" or "." ) continue;

			if ( part == ".." )
			{
				if ( parts.Count > 0 ) parts.RemoveAt( parts.Count - 1 );
				continue;
			}

			parts.Add( part );
		}

		return string.Join( '/', parts ).ToLowerInvariant();
	}

	static Material FindMaterial( string name )
	{
		var path = FindMaterialPath( name );
		if ( path is null ) return null;

		return Material.Load( path );
	}

	/// <summary>
	/// The first of <see cref="MaterialPaths"/> that's there, or null.
	/// </summary>
	static string FindMaterialPath( string name )
	{
		foreach ( var path in MaterialPaths( name ) )
		{
			if ( FileSystem.Mounted.FileExists( path ) || FileSystem.Mounted.FileExists( path + "_c" ) ) return path;
		}

		return null;
	}

	/// <summary>
	/// Makes the compressed textures a glTF file's materials draw with ahead of its being loaded, so publishing ships them:
	/// those of materials not named after a game material. Off the main thread is fine. The number made.
	/// </summary>
	public static int PrepareTextures( string path, BaseFileSystem fileSystem )
	{
		path = Resource.FixPath( path );
		var made = 0;

		try
		{
			var folder = Path.GetDirectoryName( path ) ?? "";
			var file = GltfFile.Read( fileSystem.ReadAllBytes( path ).ToArray(), relative => fileSystem.ReadAllBytes( Collapse( $"{folder}/{relative}" ) ).ToArray() );

			for ( var index = 0; index < file.Document.Materials.Count; index++ )
			{
				if ( FindMaterialPath( file.Document.Materials[index].Name ) is not null ) continue;

				foreach ( var texture in PbrTextures.Textures( PbrOf( file.Document, path, index, file.ReadImage ) ) )
				{
					if ( OpenTextures.Prepare( fileSystem, texture ) ) made++;
				}
			}
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IOException or System.Text.Json.JsonException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
			Log.Warning( $"Couldn't make the textures of {path}: {e.Message}" );
		}

		return made;
	}

	/// <summary>
	/// The game materials a glTF material's name could name, in the order they're looked for, the first there used: a path
	/// (.vmat or .pbrmat), or a name under materials/ as a .vmat, then a .pbrmat. None if it has no name.
	/// </summary>
	internal static List<string> MaterialPaths( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) ) return [];
		if ( name.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) || PbrMaterialFiles.IsPbrMaterial( name ) ) return [name];

		return [$"materials/{name}.vmat", $"materials/{name}.pbrmat"];
	}

	/// <summary>
	/// A primitive's positions in the model's space, in the game's axes and units.
	/// </summary>
	static List<Vector3> ReadPositions( GltfFile file, GltfPrimitive primitive, Matrix4x4 world )
	{
		if ( !primitive.Attributes.TryGetValue( "POSITION", out var accessor ) )
			throw new InvalidDataException( "glTF primitive has no POSITION" );

		var values = file.ReadFloats( accessor, out _ );
		var positions = new List<Vector3>( values.Length / 3 );

		for ( var v = 0; v < values.Length / 3; v++ )
		{
			positions.Add( ToGame( NumericsVector3.Transform( Read3( values, v ), world ) ) * UnitsPerMetre );
		}

		return positions;
	}

	/// <summary>
	/// A primitive's triangles, as indices into its vertices: its index accessor, or its vertices in order if it has none.
	/// </summary>
	static int[] ReadIndices( GltfFile file, GltfPrimitive primitive, int count )
	{
		if ( primitive.Mode != GltfPrimitiveMode.Triangles )
			throw new NotSupportedException( $"glTF primitive mode {primitive.Mode}: only triangles are supported" );

		if ( primitive.Indices is { } accessor ) return file.ReadIntegers( accessor );

		return Enumerable.Range( 0, count ).ToArray();
	}

	/// <param name="file">The asset.</param>
	/// <param name="primitive">The primitive to build.</param>
	/// <param name="world">Its transform into the model's space.</param>
	/// <param name="material">What it draws with.</param>
	/// <param name="boneOfJoint">For a skinned primitive, the bone of each of its skin's joints; null if it isn't.</param>
	static Mesh BuildMesh( GltfFile file, GltfPrimitive primitive, Matrix4x4 world, Material material, int[] boneOfJoint )
	{
		var positions = ReadPositions( file, primitive, world );
		var count = positions.Count;
		var indices = ReadIndices( file, primitive, count );

		var normals = ReadAttribute( file, primitive, "NORMAL", out _ );
		var tangents = ReadAttribute( file, primitive, "TANGENT", out _ );
		var uvs = ReadAttribute( file, primitive, "TEXCOORD_0", out _ );
		var colours = ReadAttribute( file, primitive, "COLOR_0", out var colourComponents );

		// Normals and tangents turn with the model, but stretch the other way when it's scaled unevenly
		Matrix4x4.Invert( world, out var inverse );
		var normalMatrix = Matrix4x4.Transpose( inverse );

		var vertices = new Vertex[count];

		for ( var v = 0; v < count; v++ )
		{
			var vertex = new Vertex( positions[v] ) { Color = Color32.White };

			if ( normals is not null )
				vertex.Normal = ToGame( NumericsVector3.Normalize( NumericsVector3.TransformNormal( Read3( normals, v ), normalMatrix ) ) );

			// glTF's bitangent is cross( normal, tangent ) * w, the engine's cross( tangent, normal ) * w (math.slangh)
			if ( tangents is not null )
			{
				var direction = ToGame( NumericsVector3.Normalize( NumericsVector3.TransformNormal( Read3( tangents, v, 4 ), world ) ) );
				vertex.Tangent = new Vector4( direction, -tangents[v * 4 + 3] );
			}

			if ( uvs is not null ) vertex.TexCoord0 = new Vector4( uvs[v * 2], uvs[v * 2 + 1], 0, 0 );
			if ( colours is not null ) vertex.Color = Colour( colours, v, colourComponents );

			vertices[v] = vertex;
		}

		if ( normals is null ) ComputeNormals( vertices, indices );
		if ( tangents is null ) ComputeTangents( vertices, indices );

		var mesh = new Mesh( material );
		if ( boneOfJoint is null ) mesh.CreateVertexBuffer<Vertex>( vertices.Length, vertices );
		else mesh.CreateVertexBuffer<SkinnedVertex>( vertices.Length, Skin( file, primitive, vertices, boneOfJoint ) );
		mesh.CreateIndexBuffer( indices.Length, indices );
		mesh.Bounds = BBox.FromPoints( vertices.Select( x => x.Position ) );
		return mesh;
	}

	static float[] ReadAttribute( GltfFile file, GltfPrimitive primitive, string name, out int components )
	{
		components = 0;
		if ( !primitive.Attributes.TryGetValue( name, out var accessor ) ) return null;

		return file.ReadFloats( accessor, out components );
	}

	static NumericsVector3 Read3( float[] values, int element, int components = 3 )
	{
		var at = element * components;
		return new NumericsVector3( values[at], values[at + 1], values[at + 2] );
	}

	/// <summary>
	/// glTF's axes (X left, Y up, Z forward) as s&amp;box's (X forward, Y left, Z up). Both are right-handed.
	/// </summary>
	internal static Vector3 ToGame( NumericsVector3 v ) => new( v.Z, v.X, v.Y );

	static Color32 Colour( float[] colours, int element, int components )
	{
		var at = element * components;
		var alpha = components == 4 ? colours[at + 3] : 1f;

		return new Color( colours[at], colours[at + 1], colours[at + 2], alpha ).ToColor32();
	}

	/// <summary>
	/// Each vertex's normal as the sum of its triangles' faces, for a primitive that has none.
	/// </summary>
	static void ComputeNormals( Vertex[] vertices, int[] indices )
	{
		for ( var i = 0; i + 2 < indices.Length; i += 3 )
		{
			var a = indices[i];
			var b = indices[i + 1];
			var c = indices[i + 2];

			var face = Vector3.Cross( vertices[b].Position - vertices[a].Position, vertices[c].Position - vertices[a].Position );
			vertices[a].Normal += face;
			vertices[b].Normal += face;
			vertices[c].Normal += face;
		}

		for ( var v = 0; v < vertices.Length; v++ )
		{
			vertices[v].Normal = vertices[v].Normal.Normal;
		}
	}

	/// <summary>
	/// Tangents for a primitive that has none, from its triangles' texture coordinates: along +u, signed so the engine's
	/// bitangent points up the texture (toward -v), as glTF's normal maps expect. Where the coordinates don't say, any
	/// direction at right angles to the normal.
	/// </summary>
	static void ComputeTangents( Vertex[] vertices, int[] indices )
	{
		var alongU = new Vector3[vertices.Length];
		var alongV = new Vector3[vertices.Length];

		for ( var i = 0; i + 2 < indices.Length; i += 3 )
		{
			var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
			var edge1 = vertices[b].Position - vertices[a].Position;
			var edge2 = vertices[c].Position - vertices[a].Position;
			var uv1 = vertices[b].TexCoord0 - vertices[a].TexCoord0;
			var uv2 = vertices[c].TexCoord0 - vertices[a].TexCoord0;

			var determinant = uv1.x * uv2.y - uv2.x * uv1.y;
			if ( MathF.Abs( determinant ) < 1e-12f ) continue;

			// How position changes with u and with v across the triangle
			var u = (edge1 * uv2.y - edge2 * uv1.y) * (1 / determinant);
			var v = (edge2 * uv1.x - edge1 * uv2.x) * (1 / determinant);

			alongU[a] += u;
			alongU[b] += u;
			alongU[c] += u;
			alongV[a] += v;
			alongV[b] += v;
			alongV[c] += v;
		}

		for ( var v = 0; v < vertices.Length; v++ )
		{
			var normal = vertices[v].Normal;
			var tangent = alongU[v] - normal * Vector3.Dot( normal, alongU[v] );
			if ( tangent.LengthSquared < 1e-12f ) tangent = MathF.Abs( normal.z ) < 0.9f ? Vector3.Cross( Vector3.Up, normal ) : Vector3.Forward;
			tangent = tangent.Normal;

			var sign = Vector3.Dot( Vector3.Cross( tangent, normal ), -alongV[v] ) < 0 ? -1 : 1;
			vertices[v].Tangent = new Vector4( tangent, sign );
		}
	}
}
