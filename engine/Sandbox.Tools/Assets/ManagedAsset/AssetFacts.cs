using Sandbox.ContentBuild;
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor;

/// <summary>
/// What was read from one file about an asset: a content build record, a resource's JSON source or a .meta. Kept while
/// the file's size and write time stay the same.
/// </summary>
internal sealed class FileFacts
{
	public long Size { get; set; }
	public long Time { get; set; }

	/// <summary>
	/// The guid a .meta names.
	/// </summary>
	public Guid? Guid { get; set; }

	/// <summary>
	/// The absolute path of the source a record is of.
	/// </summary>
	public string Source { get; set; }

	/// <summary>
	/// The record's source was declared by another compile (a material's generated texture): no file is there.
	/// </summary>
	public bool Declared { get; set; }

	/// <summary>
	/// Assets the data names, as it names them: relative or absolute, with a source's or a compiled file's extension.
	/// </summary>
	public List<string> References { get; set; }

	/// <summary>
	/// Assets the data uses if they're there and does without if not: a glTF material's game material, by its name.
	/// </summary>
	public List<string> Optional { get; set; }

	/// <summary>
	/// The files a compile read, or found missing, as they were then.
	/// </summary>
	public List<InputStamp> Inputs { get; set; }

	/// <summary>
	/// The files a compile wrote, relative to the root they're in.
	/// </summary>
	public List<string> Outputs { get; set; }

	/// <summary>
	/// Files loaded by path as they are, not compiled: navdata, a glTF's buffers and images.
	/// </summary>
	public List<string> GameFiles { get; set; }

	/// <summary>
	/// What a compile wrote for tools to read about the asset, by name.
	/// </summary>
	public Dictionary<string, string> EditInfo { get; set; }

	public static FileFacts None => new();
}

/// <summary>
/// Reads <see cref="FileFacts"/> from the open formats assets are described in. A file that can't be read or isn't well
/// formed throws, which <see cref="AssetFactsCache"/> handles.
/// </summary>
internal static class AssetFacts
{
	static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 512 };

	/// <summary>
	/// A content build record: the source it's of, what its compile read and wrote, and the other assets' compiled files
	/// it read (with a material's shader, which it reads through a special dependency).
	/// </summary>
	/// <param name="file">The record file.</param>
	/// <param name="root">The content root the record's source is in.</param>
	public static FileFacts ReadRecord( string file, string root )
	{
		var record = JsonSerializer.Deserialize<AssetRecord>( File.ReadAllText( file ) );
		if ( record?.Source is null ) return FileFacts.None;

		var facts = new FileFacts
		{
			Source = Path.Combine( root, record.Source ).Replace( '\\', '/' ),
			Declared = record.Input is not null,
			References = [],
			Inputs = record.Inputs,
			Outputs = [],
			EditInfo = record.EditInfo,
		};

		foreach ( var prerequisite in record.Prerequisites )
		{
			// Where the producer's output is in its root, which finds it whichever root has it now
			if ( !string.IsNullOrEmpty( prerequisite.Output ) )
				facts.References.Add( WithoutMod( prerequisite.Output ) );
			else
				facts.References.Add( prerequisite.File );
		}

		foreach ( var special in record.Special )
		{
			if ( special.Compiler != SlangMaterialCompiler.ShaderSpecial ) continue;

			var shader = SlangMaterialCompiler.ShaderModule( special.Name );
			if ( shader is not null ) facts.References.Add( shader );
		}

		foreach ( var output in record.Outputs.Keys )
		{
			facts.Outputs.Add( WithoutMod( output ) );
		}

		return facts;
	}

	/// <summary>
	/// An output key without the mod it's written to (transient:textures/a.vtex_c), which is relative to that mod's root.
	/// </summary>
	static string WithoutMod( string key )
	{
		var colon = key.IndexOf( ':' );
		if ( colon <= 1 ) return key;

		return key[(colon + 1)..];
	}

	/// <summary>
	/// An asset's source: a glTF model's (<see cref="ReadGltf"/>), a .pbrmat's, a sound's, else a resource's JSON
	/// (<see cref="ReadJson"/>).
	/// </summary>
	/// <param name="file">The source file.</param>
	/// <param name="root">The content root it's in.</param>
	public static FileFacts ReadSource( string file, string root )
	{
		if ( GltfModels.IsGltf( file ) ) return ReadGltf( file, root );
		if ( PbrMaterialFiles.IsPbrMaterial( file ) ) return ReadPbrMaterial( file, root );
		if ( OpenSounds.IsSource( file ) ) return ReadSound( file, root );

		return ReadJson( file );
	}

	/// <summary>
	/// A sound's source: the sound managed code compiles from it, which ships with it.
	/// </summary>
	public static FileFacts ReadSound( string file, string root )
	{
		return new FileFacts { References = [], GameFiles = [OpenSounds.CompiledPath( file[root.Length..].ToLowerInvariant() )] };
	}

	/// <summary>
	/// A .pbrmat: the images it names, relative to it, and the compressed textures made from them, which ship with it.
	/// </summary>
	public static FileFacts ReadPbrMaterial( string file, string root )
	{
		var facts = new FileFacts { References = [], GameFiles = [] };
		var pbr = PbrMaterialFiles.Describe( File.ReadAllBytes( file ), file[root.Length..].ToLowerInvariant() );
		if ( pbr is null ) return facts;

		foreach ( var image in new[] { pbr.BaseColor, pbr.MetallicRoughness, pbr.Normal, pbr.Occlusion, pbr.Emissive } )
		{
			if ( image is not null ) facts.GameFiles.Add( image.Name );
		}

		facts.GameFiles.AddRange( PbrTextures.CompiledPaths( pbr ) );
		return facts;
	}

	/// <summary>
	/// A resource's JSON source: every string in it that could be a file path, and the data files it references. Nothing
	/// for a file that isn't JSON.
	/// </summary>
	public static FileFacts ReadJson( string file )
	{
		if ( !StartsLikeJson( file ) ) return FileFacts.None;

		var bytes = File.ReadAllBytes( file ).AsSpan();
		if ( bytes.StartsWith( ByteOrderMark ) ) bytes = bytes[ByteOrderMark.Length..];

		var facts = new FileFacts { References = [], GameFiles = [] };
		Walk( JsonNode.Parse( bytes, default, JsonOptions ), facts );
		return facts;
	}

	static ReadOnlySpan<byte> ByteOrderMark => [0xEF, 0xBB, 0xBF];

	/// <summary>
	/// Whether the file's first character, after any byte order mark and white space, opens a JSON object or array.
	/// </summary>
	static bool StartsLikeJson( string file )
	{
		using var stream = File.OpenRead( file );

		Span<byte> head = stackalloc byte[64];
		var text = head[..stream.Read( head )];
		if ( text.StartsWith( ByteOrderMark ) ) text = text[ByteOrderMark.Length..];

		foreach ( var b in text )
		{
			if ( b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' ) continue;

			return b is (byte)'{' or (byte)'[';
		}

		return false;
	}

	/// <summary>
	/// Collects strings that look like paths, as a resource compile's JSON scan does (<see cref="ResourceCompileContextImp.ScanJson"/>):
	/// type metadata isn't read, and a file reference object is a data file.
	/// </summary>
	static void Walk( JsonNode node, FileFacts facts )
	{
		if ( node is JsonArray array )
		{
			foreach ( var item in array )
			{
				Walk( item, facts );
			}

			return;
		}

		if ( node is JsonObject obj )
		{
			if ( IsFileReference( obj, out var path ) )
			{
				if ( !string.IsNullOrWhiteSpace( path ) ) facts.GameFiles.Add( path );
				return;
			}

			foreach ( var (key, child) in obj )
			{
				if ( ResourceJsonMetadata.IsTypeMetadata( obj, key ) ) continue;

				Walk( child, facts );
			}

			return;
		}

		if ( node is not JsonValue value ) return;
		if ( !value.TryGetValue<string>( out var text ) ) return;

		if ( LooksLikePath( text ) ) facts.References.Add( text );
	}

	static bool IsFileReference( JsonObject obj, out string path )
	{
		path = null;

		if ( obj["$reference_type"] is not JsonValue type ) return false;
		if ( !type.TryGetValue<string>( out var name ) || name != FileReference.ReferenceTypeName ) return false;

		if ( obj["path"] is JsonValue value ) value.TryGetValue( out path );
		return true;
	}

	/// <summary>
	/// A string ending in a file extension: a dot after the last slash, then up to 16 letters, digits or underscores.
	/// </summary>
	static bool LooksLikePath( string text )
	{
		if ( text.Length < 3 || text.Length > 260 ) return false;

		var dot = text.LastIndexOf( '.' );
		if ( dot <= 0 || dot == text.Length - 1 ) return false;
		if ( text.Length - dot - 1 > 16 ) return false;
		if ( dot < text.LastIndexOf( '/' ) || dot < text.LastIndexOf( '\\' ) ) return false;

		foreach ( var c in text.AsSpan( dot + 1 ) )
		{
			if ( !char.IsAsciiLetterOrDigit( c ) && c != '_' ) return false;
		}

		return text.AsSpan().IndexOfAny( '\n', '\r' ) < 0;
	}

	/// <summary>
	/// A glTF model (.gltf, .glb): the game materials its materials name, which it uses if they're there, and the files
	/// it reads beside it (buffers, images) and the compressed textures made from its images, which ship with it. Those
	/// are relative to it, as its loader reads them.
	/// </summary>
	public static FileFacts ReadGltf( string file, string root )
	{
		var document = GltfFile.ReadDocument( File.ReadAllBytes( file ) );
		var facts = new FileFacts { References = [], Optional = [], GameFiles = [] };

		// A file that isn't well formed can have nulls for its lists and their items
		foreach ( var material in document.Materials ?? [] )
		{
			facts.Optional.AddRange( GltfModels.MaterialPaths( material?.Name ) );
		}

		var folder = Path.GetDirectoryName( file );

		foreach ( var buffer in document.Buffers ?? [] )
		{
			var path = GltfFilePath( buffer?.Uri, folder, root );
			if ( path is not null ) facts.GameFiles.Add( path );
		}

		foreach ( var image in document.Images ?? [] )
		{
			var path = GltfFilePath( image?.Uri, folder, root );
			if ( path is not null ) facts.GameFiles.Add( path );
		}

		// The compressed textures made from its materials' images, which the editor makes as it loads the model
		var relative = file[root.Length..].ToLowerInvariant();
		var materials = document.Materials ?? [];

		for ( var index = 0; index < materials.Count; index++ )
		{
			if ( document.Textures is null || document.Images is null ) break;
			if ( materials[index] is null ) continue;

			var pbr = GltfModels.PbrOf( document, relative, index, _ => null );
			facts.GameFiles.AddRange( PbrTextures.CompiledPaths( pbr ) );
		}

		return facts;
	}

	/// <summary>
	/// A file a glTF names by URI, relative to the root: null for none, a data URI or another scheme's, or one outside the root.
	/// </summary>
	static string GltfFilePath( string uri, string folder, string root )
	{
		if ( string.IsNullOrEmpty( uri ) || uri.Contains( ':' ) ) return null;

		var full = Path.GetFullPath( Path.Combine( folder, Uri.UnescapeDataString( uri ) ) ).Replace( '\\', '/' );
		if ( !full.StartsWith( root, StringComparison.OrdinalIgnoreCase ) ) return null;

		return full[root.Length..];
	}

	/// <summary>
	/// The guid a .meta file names, if it names one.
	/// </summary>
	public static FileFacts ReadMeta( string file )
	{
		using var stream = File.OpenRead( file );
		using var document = JsonDocument.Parse( stream, JsonOptions );

		var root = document.RootElement;
		if ( root.ValueKind != JsonValueKind.Object ) return FileFacts.None;
		if ( !root.TryGetProperty( "guid", out var guid ) ) return FileFacts.None;
		if ( guid.ValueKind != JsonValueKind.String ) return FileFacts.None;
		if ( !guid.TryGetGuid( out var value ) ) return FileFacts.None;

		return new FileFacts { Guid = value };
	}
}
