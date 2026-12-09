using System;
using System.Collections.Concurrent;
using System.IO;

namespace Editor;

/// <summary>
/// A file's size and last write time, which say whether what was read from it still holds.
/// </summary>
internal readonly record struct DiskStamp( long Size, long Time )
{
	public static DiskStamp Of( FileInfo file ) => new( file.Length, file.LastWriteTimeUtc.Ticks );
}

/// <summary>
/// An asset on disk: its source, its compiled file or both, in one content root.
/// </summary>
/// <param name="Root">The content root, absolute, with forward slashes and a trailing slash.</param>
/// <param name="Path">Root-relative and lowercase, with its type's primary extension (textures/wood.jpg for wood.png).</param>
/// <param name="Type">Its type's primary extension.</param>
internal sealed record IndexedAsset( string Root, string Path, string Type )
{
	/// <summary>
	/// Absolute path of the source file, as the disk spells it, or null.
	/// </summary>
	public string Source { get; init; }

	public DiskStamp SourceStamp { get; init; }

	/// <summary>
	/// Absolute path of the compiled file, as the disk spells it, or null.
	/// </summary>
	public string Compiled { get; init; }

	/// <summary>
	/// Absolute path of its .meta file, or null if it has none.
	/// </summary>
	public string Meta { get; init; }

	public DiskStamp MetaStamp { get; init; }

	/// <summary>
	/// The guid its .meta gives it, or empty.
	/// </summary>
	public Guid Guid { get; init; }

	/// <summary>
	/// The source if there is one, else the compiled file.
	/// </summary>
	public string Primary => Source ?? Compiled;

	/// <summary>
	/// <see cref="Primary"/> relative to the root, lowercase: textures/wood.png.
	/// </summary>
	public string RelativePath => Primary[Root.Length..].ToLowerInvariant();
}

/// <summary>
/// The assets in a list of content roots, found by scanning them. A source and its compiled file are one asset, named
/// by its root-relative path; where roots share a path, the first root's asset is the one found. No engine calls, so
/// it can be built off the main thread.
/// </summary>
internal sealed class AssetIndex
{
	/// <summary>
	/// The asset a file belongs to, and whether the file is its compiled one.
	/// </summary>
	readonly record struct FileOwner( string Path, string Type, bool IsCompiled );

	static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

	readonly string[] roots;
	readonly Func<string, string> typeOf;
	readonly Func<string, DiskStamp, Guid> readGuid;

	/// <summary>
	/// Every root's assets, shadowed or not, by root and path.
	/// </summary>
	readonly ConcurrentDictionary<string, IndexedAsset> entries = new( StringComparer.OrdinalIgnoreCase );

	readonly ConcurrentDictionary<string, IndexedAsset> byPath = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<string, IndexedAsset> byFile = new( StringComparer.OrdinalIgnoreCase );
	readonly ConcurrentDictionary<Guid, IndexedAsset> byGuid = new();
	readonly ConcurrentDictionary<string, ConcurrentDictionary<string, IndexedAsset>> byType = new( StringComparer.OrdinalIgnoreCase );

	/// <param name="roots">Absolute content folders, in the order they're searched.</param>
	/// <param name="typeOf">An extension's type: lowercase and without the dot ("png") to its type's primary extension
	/// ("jpg"), or null if no asset has it.</param>
	/// <param name="readGuid">The guid a .meta file names, given its path and stamp.</param>
	public AssetIndex( IEnumerable<string> roots, Func<string, string> typeOf, Func<string, DiskStamp, Guid> readGuid )
	{
		this.roots = roots.Select( NormalizeRoot ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		this.typeOf = typeOf;
		this.readGuid = readGuid;
	}

	public IReadOnlyList<string> Roots => roots;

	/// <summary>
	/// Every asset found, one per path.
	/// </summary>
	public ICollection<IndexedAsset> All => byPath.Values;

	/// <summary>
	/// Scans every root, replacing what was found before.
	/// </summary>
	public void Scan()
	{
		var perRoot = new List<IndexedAsset>[roots.Length];
		Parallel.For( 0, roots.Length, i => perRoot[i] = ScanRoot( roots[i] ) );

		var scanned = new List<IndexedAsset>();
		foreach ( var assets in perRoot )
		{
			scanned.AddRange( assets );
		}

		// Reading the .meta files is most of a scan
		Parallel.For( 0, scanned.Count, i => scanned[i] = WithGuid( scanned[i] ) );

		entries.Clear();
		byPath.Clear();
		byFile.Clear();
		byGuid.Clear();
		byType.Clear();

		// In root order, so the first root's asset takes a shared path
		foreach ( var asset in scanned )
		{
			entries[asset.Root + asset.Path] = asset;

			if ( byPath.TryAdd( asset.Path, asset ) )
				List( asset );
		}
	}

	/// <summary>
	/// Finds an asset by its path relative to the roots (with its type's extension or its file's own) or by the
	/// absolute path of its source or compiled file.
	/// </summary>
	public IndexedAsset Find( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return null;

		path = path.Replace( '\\', '/' );
		if ( System.IO.Path.IsPathFullyQualified( path ) ) return byFile.GetValueOrDefault( path );

		path = path.TrimStart( '/' );
		if ( byPath.TryGetValue( path, out var asset ) ) return asset;

		// A file's own relative path: textures/wood.png, models/box.vmdl_c
		if ( !TryClassify( path.ToLowerInvariant(), out var owner ) ) return null;

		return byPath.GetValueOrDefault( owner.Path );
	}

	public IndexedAsset Find( Guid guid )
	{
		if ( guid == Guid.Empty ) return null;

		return byGuid.GetValueOrDefault( guid );
	}

	/// <summary>
	/// The path of the asset a file belongs to, whether or not it's there: a root-relative or absolute file, with a
	/// source's or a compiled file's extension. Null if it's outside the roots or no asset type has its extension.
	/// </summary>
	public string PathOf( string file )
	{
		if ( string.IsNullOrWhiteSpace( file ) ) return null;

		var relative = file.Replace( '\\', '/' );
		if ( System.IO.Path.IsPathFullyQualified( relative ) )
		{
			var full = Normalize( relative );

			var root = RootOf( full );
			if ( root is null ) return null;

			relative = full[root.Length..];
		}

		if ( !TryClassify( relative.TrimStart( '/' ).ToLowerInvariant(), out var owner ) ) return null;

		return owner.Path;
	}

	/// <summary>
	/// The assets of a type, by its primary extension.
	/// </summary>
	public IEnumerable<IndexedAsset> OfType( string type )
	{
		if ( !byType.TryGetValue( type, out var assets ) ) return [];

		return assets.Values;
	}

	/// <summary>
	/// A file or folder under a root was written, made, deleted or renamed: reads what it holds again. Returns the paths
	/// of the assets it changed, which <see cref="Find(string)"/> no longer finds if they're gone.
	/// </summary>
	public List<string> Refresh( string path )
	{
		path = Normalize( path );

		var root = RootOf( path );
		if ( root is null ) return [];

		var relative = path[root.Length..].ToLowerInvariant();
		var isFolder = Directory.Exists( path );

		// A .meta belongs to the asset of the file it's named after
		var named = relative.EndsWith( ".meta" ) ? relative[..^5] : relative;

		if ( !isFolder && TryClassify( named, out var owner ) )
		{
			Reread( root, owner.Path, owner.Type, path, owner.IsCompiled );
			return [owner.Path];
		}

		// Some other file
		if ( !isFolder && System.IO.Path.HasExtension( relative ) ) return [];

		return RefreshFolder( root, path );
	}

	/// <summary>
	/// Reads everything known under a folder again, then everything in it now.
	/// </summary>
	List<string> RefreshFolder( string root, string folder )
	{
		var changed = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var known in KnownUnder( root, folder + "/" ) )
		{
			Reread( root, known.Path, known.Type, null, false );
			changed.Add( known.Path );
		}

		if ( Directory.Exists( folder ) )
		{
			foreach ( var file in new DirectoryInfo( folder ).EnumerateFiles( "*", Recursive ) )
			{
				if ( !TryClassify( Relative( root, file.FullName ), out var owner ) ) continue;

				Reread( root, owner.Path, owner.Type, Normalize( file.FullName ), owner.IsCompiled );
				changed.Add( owner.Path );
			}
		}

		return [.. changed];
	}

	List<IndexedAsset> KnownUnder( string root, string folder )
	{
		var found = new List<IndexedAsset>();

		foreach ( var asset in entries.Values )
		{
			if ( asset.Root != root ) continue;
			if ( !asset.Primary.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) ) continue;

			found.Add( asset );
		}

		return found;
	}

	/// <summary>
	/// Reads one root's asset at a path from disk again, then lists whichever root's asset the path finds now.
	/// <paramref name="changedFile"/> is the file that changed, if it's one of the asset's own or its .meta.
	/// </summary>
	void Reread( string root, string path, string type, string changedFile, bool changedIsCompiled )
	{
		var previous = entries.GetValueOrDefault( root + path );
		var asset = new IndexedAsset( root, path, type );

		var source = previous?.Source;
		if ( changedFile is not null && !changedIsCompiled && !changedFile.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) )
			source = changedFile;

		var sourceInfo = source is null ? null : new FileInfo( source );
		if ( sourceInfo is { Exists: true } )
			asset = asset with { Source = source, SourceStamp = DiskStamp.Of( sourceInfo ) };

		var compiled = previous?.Compiled ?? root + CompiledFile( path, type );
		if ( changedFile is not null && changedIsCompiled )
			compiled = changedFile;

		if ( File.Exists( compiled ) )
			asset = asset with { Compiled = compiled };

		if ( IsAsset( asset ) )
			entries[root + path] = WithGuid( WithMeta( asset ) );
		else
			entries.TryRemove( root + path, out _ );

		Relist( path );
	}

	/// <summary>
	/// Lists the asset a path finds now: the first root's that has it.
	/// </summary>
	void Relist( string path )
	{
		if ( byPath.TryRemove( path, out var listed ) )
			Unlist( listed );

		foreach ( var root in roots )
		{
			if ( !entries.TryGetValue( root + path, out var asset ) ) continue;

			byPath[path] = asset;
			List( asset );
			return;
		}
	}

	void List( IndexedAsset asset )
	{
		if ( asset.Source is not null ) byFile[asset.Source] = asset;
		if ( asset.Compiled is not null ) byFile[asset.Compiled] = asset;
		if ( asset.Guid != Guid.Empty ) byGuid[asset.Guid] = asset;

		var ofType = byType.GetOrAdd( asset.Type, _ => new( StringComparer.OrdinalIgnoreCase ) );
		ofType[asset.Path] = asset;
	}

	void Unlist( IndexedAsset asset )
	{
		if ( asset.Source is not null ) byFile.TryRemove( asset.Source, out _ );
		if ( asset.Compiled is not null ) byFile.TryRemove( asset.Compiled, out _ );
		if ( asset.Guid != Guid.Empty ) byGuid.TryRemove( asset.Guid, out _ );

		if ( byType.TryGetValue( asset.Type, out var ofType ) )
			ofType.TryRemove( asset.Path, out _ );
	}

	List<IndexedAsset> ScanRoot( string root )
	{
		var folder = new DirectoryInfo( root );
		if ( !folder.Exists ) return [];

		var assets = new Dictionary<string, IndexedAsset>( StringComparer.Ordinal );
		var metas = new Dictionary<string, FileInfo>( StringComparer.Ordinal );

		foreach ( var file in folder.EnumerateFiles( "*", Recursive ) )
		{
			var relative = Relative( root, file.FullName );
			if ( relative.EndsWith( ".meta" ) )
			{
				metas[relative[..^5]] = file;
				continue;
			}

			if ( !TryClassify( relative, out var owner ) ) continue;

			var asset = assets.GetValueOrDefault( owner.Path ) ?? new IndexedAsset( root, owner.Path, owner.Type );

			if ( owner.IsCompiled )
				asset = asset with { Compiled = Normalize( file.FullName ) };
			else if ( asset.Source is null )
				asset = asset with { Source = Normalize( file.FullName ), SourceStamp = DiskStamp.Of( file ) };

			assets[owner.Path] = asset;
		}

		var found = new List<IndexedAsset>( assets.Count );
		foreach ( var asset in assets.Values )
		{
			if ( !IsAsset( asset ) ) continue;

			if ( metas.TryGetValue( MetaOwner( asset ), out var meta ) )
				found.Add( asset with { Meta = Normalize( meta.FullName ), MetaStamp = DiskStamp.Of( meta ) } );
			else
				found.Add( asset );
		}

		return found;
	}

	static bool IsAsset( IndexedAsset asset )
	{
		if ( asset.Source is not null ) return true;
		if ( asset.Compiled is null ) return false;

		// A map's .vpk only counts beside its .vmap
		return asset.Type != "vmap";
	}

	/// <summary>
	/// The file a .meta is named after, root-relative: the source, or the asset's path if it only has a compiled file.
	/// </summary>
	static string MetaOwner( IndexedAsset asset )
	{
		if ( asset.Source is null ) return asset.Path;

		return asset.RelativePath;
	}

	static IndexedAsset WithMeta( IndexedAsset asset )
	{
		var meta = new FileInfo( asset.Root + MetaOwner( asset ) + ".meta" );
		if ( !meta.Exists ) return asset;

		return asset with { Meta = Normalize( meta.FullName ), MetaStamp = DiskStamp.Of( meta ) };
	}

	IndexedAsset WithGuid( IndexedAsset asset )
	{
		if ( asset.Meta is null ) return asset;

		return asset with { Guid = readGuid( asset.Meta, asset.MetaStamp ) };
	}

	/// <summary>
	/// The asset a root-relative, lowercase file belongs to. False if it isn't an asset's.
	/// </summary>
	bool TryClassify( string relative, out FileOwner owner )
	{
		owner = default;

		var dot = relative.LastIndexOf( '.' );
		if ( dot < 0 || dot < relative.LastIndexOf( '/' ) ) return false;

		// What a map's lighting bake caches beside it is the bake's, not assets
		if ( relative.Contains( "_bakeresourcecache/" ) ) return false;

		var extension = relative[(dot + 1)..];
		var compiledFrom = CompiledFrom( extension );

		var type = typeOf( compiledFrom ?? extension );
		if ( type is null ) return false;

		owner = new FileOwner( relative[..(dot + 1)] + type, type, compiledFrom is not null );
		return true;
	}

	/// <summary>
	/// The source extension a compiled file's extension is for (vmdl for vmdl_c, vmap for vpk), or null if it isn't
	/// a compiled file's.
	/// </summary>
	static string CompiledFrom( string extension )
	{
		if ( extension == "vpk" ) return "vmap";
		if ( extension.EndsWith( "_c" ) ) return extension[..^2];

		return null;
	}

	/// <summary>
	/// An asset's compiled file, root-relative: models/box.vmdl_c, or maps/dm.vpk for a map.
	/// </summary>
	static string CompiledFile( string path, string type )
	{
		if ( type == "vmap" ) return System.IO.Path.ChangeExtension( path, "vpk" );

		return path + "_c";
	}

	string RootOf( string path )
	{
		foreach ( var root in roots )
		{
			if ( path.StartsWith( root, StringComparison.OrdinalIgnoreCase ) ) return root;
		}

		return null;
	}

	static string Relative( string root, string file ) => file[root.Length..].Replace( '\\', '/' ).ToLowerInvariant();

	static string Normalize( string path ) => System.IO.Path.GetFullPath( path ).Replace( '\\', '/' );

	static string NormalizeRoot( string root ) => Normalize( root ).TrimEnd( '/' ) + "/";
}
