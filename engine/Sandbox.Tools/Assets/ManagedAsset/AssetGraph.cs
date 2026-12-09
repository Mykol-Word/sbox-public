using System;
using System.Collections.Concurrent;
using System.IO;

namespace Editor;

/// <summary>
/// How assets depend on each other, from open data: content build records (what a compile read and wrote), the JSON
/// sources of resources (the paths they name) and glTF models (the materials and files they use). Edges are held by
/// asset path and resolved through the <see cref="AssetIndex"/> when asked, so an asset that turns up later is found by
/// whatever already named it.
/// </summary>
internal sealed class AssetGraph
{
	/// <summary>
	/// The edges into each asset: rebuilt whole when facts change, then swapped in.
	/// </summary>
	sealed record Incoming( Dictionary<string, HashSet<string>> Dependants, Dictionary<string, HashSet<string>> Parents );

	readonly AssetIndex index;
	readonly AssetFactsCache cache;
	readonly IReadOnlyList<(string Root, string Records)> stores;
	readonly string imageType;

	/// <summary>
	/// Record facts by the path of the asset they're of. Replaced whole when records are read again.
	/// </summary>
	volatile Dictionary<string, FileFacts> records = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// JSON source facts by the path of the asset they're of.
	/// </summary>
	readonly ConcurrentDictionary<string, FileFacts> sources = new( StringComparer.OrdinalIgnoreCase );

	volatile Incoming incoming = new( [], [] );

	/// <param name="index">The assets edges are resolved to.</param>
	/// <param name="cache">Where what's read from records and sources is kept.</param>
	/// <param name="stores">Each content root that has content build state, with the folder of its records, in root order.</param>
	/// <param name="imageType">The image type's primary extension. A resource's compile reads the images it names; it
	/// doesn't load them with it.</param>
	public AssetGraph( AssetIndex index, AssetFactsCache cache, IReadOnlyList<(string Root, string Records)> stores, string imageType )
	{
		this.index = index;
		this.cache = cache;
		this.stores = stores;
		this.imageType = "." + imageType;
	}

	/// <summary>
	/// Reads every record and every asset's source, then relates them.
	/// </summary>
	public void Build()
	{
		ReadRecords();

		sources.Clear();
		ReadSources( index.All );

		Relate();
	}

	/// <summary>
	/// The sources of these assets may have changed, or the assets may be gone.
	/// </summary>
	public void Refresh( IEnumerable<string> paths )
	{
		var assets = new List<IndexedAsset>();

		foreach ( var path in paths )
		{
			sources.TryRemove( path, out _ );

			var asset = index.Find( path );
			if ( asset is not null ) assets.Add( asset );
		}

		ReadSources( assets );
		Relate();
	}

	/// <summary>
	/// Reads the records of every store, again only where they changed: after a content build.
	/// </summary>
	public void RefreshRecords()
	{
		ReadRecords();
		Relate();
	}

	void ReadRecords()
	{
		var files = new List<(string File, DiskStamp Stamp, string Root)>();

		foreach ( var (root, folder) in stores )
		{
			var directory = new DirectoryInfo( folder );
			if ( !directory.Exists ) continue;

			foreach ( var record in directory.EnumerateFiles( "*.json" ) )
			{
				files.Add( (record.FullName, DiskStamp.Of( record ), root) );
			}
		}

		var read = new FileFacts[files.Count];
		Parallel.For( 0, files.Count, i =>
		{
			var (file, stamp, root) = files[i];
			read[i] = cache.Get( file, stamp, x => AssetFacts.ReadRecord( x, root ) );
		} );

		var byAsset = new Dictionary<string, FileFacts>( StringComparer.OrdinalIgnoreCase );
		foreach ( var facts in read )
		{
			var path = index.PathOf( facts.Source );
			if ( path is null ) continue;

			// Stores are in root order: where roots share a path, the first root's record is kept
			byAsset.TryAdd( path, facts );
		}

		records = byAsset;
	}

	void ReadSources( IEnumerable<IndexedAsset> assets )
	{
		Parallel.ForEach( assets, asset =>
		{
			if ( asset.Source is null ) return;

			var facts = cache.Get( asset.Source, asset.SourceStamp, x => AssetFacts.ReadSource( x, asset.Root ) );
			if ( facts.References is null ) return;

			sources[asset.Path] = facts;
		} );
	}

	/// <summary>
	/// Builds the edges into each asset from the edges out of every asset with facts.
	/// </summary>
	public void Relate()
	{
		var dependants = new Dictionary<string, HashSet<string>>( StringComparer.OrdinalIgnoreCase );
		var parents = new Dictionary<string, HashSet<string>>( StringComparer.OrdinalIgnoreCase );

		var described = new HashSet<string>( records.Keys, StringComparer.OrdinalIgnoreCase );
		described.UnionWith( sources.Keys );

		foreach ( var path in described )
		{
			foreach ( var used in Uses( path ) )
			{
				Add( dependants, used, path );
			}

			foreach ( var child in Children( path ) )
			{
				Add( parents, child, path );
			}
		}

		incoming = new Incoming( dependants, parents );
	}

	static void Add( Dictionary<string, HashSet<string>> edges, string to, string from )
	{
		if ( !edges.TryGetValue( to, out var set ) )
		{
			set = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			edges[to] = set;
		}

		set.Add( from );
	}

	/// <summary>
	/// The assets an asset uses: what its data names (but images, which only its compile reads) and what it uses if it's
	/// there, what its compile made besides its own compiled file, and the compiled assets its compile read.
	/// </summary>
	public List<string> References( string path, bool deep ) => Collect( path, deep, Uses );

	/// <summary>
	/// The assets that use an asset.
	/// </summary>
	public List<string> Dependants( string path, bool deep ) => Collect( path, deep, x => IncomingOf( incoming.Dependants, x ) );

	/// <summary>
	/// The assets whose compiles made an asset.
	/// </summary>
	public List<string> Parents( string path, bool deep ) => Collect( path, deep, x => IncomingOf( incoming.Parents, x ) );

	/// <summary>
	/// Whether another asset's compile made this one.
	/// </summary>
	public bool IsChild( string path ) => incoming.Parents.ContainsKey( path );

	/// <summary>
	/// Whether a content build record describes the asset's last compile.
	/// </summary>
	public bool HasRecord( string path ) => records.ContainsKey( path );

	/// <summary>
	/// Edit info the asset's last compile wrote, or null if it wrote none of that name or no record describes it.
	/// </summary>
	public string EditInfo( string path, string name )
	{
		if ( !records.TryGetValue( path, out var record ) ) return null;
		if ( record.EditInfo is null ) return null;

		return record.EditInfo.GetValueOrDefault( name );
	}

	/// <summary>
	/// Whether the asset's last compile still holds as far as file stamps tell: every file it read, or found missing,
	/// is as it was. False if no record describes it. A file touched without changing counts as changed until the
	/// content build checks it again.
	/// </summary>
	public bool IsCurrent( string path )
	{
		if ( !records.TryGetValue( path, out var record ) ) return false;

		foreach ( var input in record.Inputs ?? [] )
		{
			var file = new FileInfo( input.Path );
			if ( file.Exists != input.Exists ) return false;
			if ( !file.Exists ) continue;

			if ( file.Length != input.Size || file.LastWriteTimeUtc.Ticks != input.Time ) return false;
		}

		return true;
	}

	/// <summary>
	/// The assets an asset's compile read.
	/// </summary>
	public List<string> CompileInputs( string path )
	{
		var found = new List<string>();

		// A declared child is compiled from bytes its declaring compile gave it; what that read is the other's
		var record = records.GetValueOrDefault( path );
		if ( record is null || record.Declared ) return found;

		foreach ( var input in FilesRead( record ) )
		{
			var asset = index.Find( index.PathOf( input ) );
			if ( asset is null || asset.Path == path ) continue;
			if ( found.Contains( asset.Path ) ) continue;

			found.Add( asset.Path );
		}

		return found;
	}

	/// <summary>
	/// The files an asset's compile read besides its own source, absolute.
	/// </summary>
	public List<string> Inputs( string path )
	{
		var facts = records.GetValueOrDefault( path );
		if ( facts is null ) return [];

		var found = new List<string>();
		foreach ( var input in FilesRead( facts ) )
		{
			if ( SameFile( input, facts.Source ) ) continue;

			found.Add( input );
		}

		return found;
	}

	/// <summary>
	/// Paths an asset's data names with an asset type's own extension where no asset is: assets it would use if they were there.
	/// </summary>
	public List<string> Unrecognized( string path )
	{
		var found = new List<string>();

		foreach ( var name in Named( path ) )
		{
			// Absolute, or something else: "prop:models/wheel.vmdl" names a spawnable
			if ( name.Contains( ':' ) ) continue;

			var target = index.PathOf( name );
			if ( target is null || index.Find( target ) is not null ) continue;

			// A missing .png isn't taken for an asset, only a missing .vmdl
			if ( !HasTypeExtension( name, target ) ) continue;

			found.Add( name );
		}

		return found;
	}

	/// <summary>
	/// Files a resource loads by path, which ship with it: the data files it names (a glTF's buffers and images), and the
	/// resources its compile generated for the ones embedded in it, as compiled paths.
	/// </summary>
	public List<string> GameFiles( string path )
	{
		var found = new List<string>();

		if ( !sources.TryGetValue( path, out var facts ) ) return found;

		found.AddRange( facts.GameFiles ?? [] );

		foreach ( var output in records.GetValueOrDefault( path )?.Outputs ?? [] )
		{
			if ( index.PathOf( output ) == path ) continue;

			found.Add( output );
		}

		return found;
	}

	HashSet<string> Uses( string path )
	{
		var uses = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var name in Named( path ) )
		{
			var used = index.PathOf( name );
			if ( used is null || IsImage( used ) ) continue;

			uses.Add( used );
		}

		// Never missing, so never unrecognized: what's not there it does without
		foreach ( var name in sources.GetValueOrDefault( path )?.Optional ?? [] )
		{
			var used = index.PathOf( name );
			if ( used is not null ) uses.Add( used );
		}

		foreach ( var child in Children( path ) )
		{
			uses.Add( child );
		}

		// An input that's compiled itself (an animation's skeleton) is one it loads; a model's .fbx isn't
		foreach ( var input in FilesRead( records.GetValueOrDefault( path ) ) )
		{
			var asset = index.Find( index.PathOf( input ) );
			if ( asset?.Compiled is null ) continue;

			uses.Add( asset.Path );
		}

		uses.Remove( path );
		return uses;
	}

	/// <summary>
	/// The files a record's compile read: those it found missing aren't.
	/// </summary>
	static IEnumerable<string> FilesRead( FileFacts record )
	{
		foreach ( var input in record?.Inputs ?? [] )
		{
			if ( input.Exists ) yield return input.Path;
		}
	}

	/// <summary>
	/// What an asset's record and its JSON source name.
	/// </summary>
	IEnumerable<string> Named( string path )
	{
		var names = new List<string>();

		if ( records.TryGetValue( path, out var record ) )
			names.AddRange( record.References ?? [] );

		if ( sources.TryGetValue( path, out var source ) )
			names.AddRange( source.References );

		return names;
	}

	/// <summary>
	/// The assets an asset's compile made: its other outputs, and the children it declared for the build to compile on
	/// their own (a material's generated textures).
	/// </summary>
	IEnumerable<string> Children( string path )
	{
		var record = records.GetValueOrDefault( path );
		if ( record is null ) yield break;

		foreach ( var output in record.Outputs ?? [] )
		{
			var child = index.PathOf( output );
			if ( child is null || child == path ) continue;

			yield return child;
		}

		foreach ( var name in record.References ?? [] )
		{
			var child = index.PathOf( name );
			if ( child is null || !IsDeclared( child ) ) continue;

			yield return child;
		}
	}

	bool IsDeclared( string path )
	{
		if ( !records.TryGetValue( path, out var record ) ) return false;

		return record.Declared;
	}

	static IEnumerable<string> IncomingOf( Dictionary<string, HashSet<string>> edges, string path )
	{
		if ( !edges.TryGetValue( path, out var from ) ) return [];

		return from;
	}

	/// <summary>
	/// The assets one step from an asset, or every step if <paramref name="deep"/>, that are there now.
	/// </summary>
	List<string> Collect( string path, bool deep, Func<string, IEnumerable<string>> step )
	{
		var found = new List<string>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { path };
		var pending = new Queue<string>();
		pending.Enqueue( path );

		while ( pending.TryDequeue( out var current ) )
		{
			foreach ( var next in step( current ) )
			{
				if ( !seen.Add( next ) ) continue;
				if ( index.Find( next ) is null ) continue;

				found.Add( next );
				if ( deep ) pending.Enqueue( next );
			}
		}

		return found;
	}

	bool IsImage( string path ) => path.EndsWith( imageType, StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Whether a name has its asset's own extension (models/a.vmdl or models/a.vmdl_c for models/a.vmdl).
	/// </summary>
	static bool HasTypeExtension( string name, string path )
	{
		var extension = Path.GetExtension( name );
		if ( extension.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) extension = extension[..^2];

		return string.Equals( extension, Path.GetExtension( path ), StringComparison.OrdinalIgnoreCase );
	}

	static bool SameFile( string a, string b )
	{
		if ( a is null || b is null ) return false;

		return string.Equals( Path.GetFullPath( a ), Path.GetFullPath( b ), StringComparison.OrdinalIgnoreCase );
	}
}
