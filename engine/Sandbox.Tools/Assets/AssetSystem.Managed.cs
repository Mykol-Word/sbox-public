using NativeEngine;
using System;
using System.Collections.Concurrent;
using System.IO;

namespace Editor;

/// <summary>
/// The switches that pick the asset system, read before the engine starts: nothing else here, so reading them
/// initializes nothing else early.
/// </summary>
internal static class AssetSystemSwitches
{
	/// <summary>
	/// The managed asset system answers for the content roots' assets (-managedassets).
	/// </summary>
	public static bool Managed => Sandbox.Utility.CommandLine.HasSwitch( "-managedassets" );

	/// <summary>
	/// Whether native's asset system does its work. The managed one turns it off (native's -disableassetsystem), unless
	/// -nativeassetsystem keeps it running alongside. Off, it still lists assets for native tools, but reads nothing about
	/// them: no dependencies, no edit info.
	/// </summary>
	public static bool NativeRuns
	{
		get
		{
			if ( Sandbox.Utility.CommandLine.HasSwitch( "-disableassetsystem" ) ) return false;
			if ( !Managed ) return true;

			return Sandbox.Utility.CommandLine.HasSwitch( "-nativeassetsystem" );
		}
	}
}

/// <summary>
/// The managed asset system, behind -managedassets: an <see cref="AssetIndex"/> of the content roots and an
/// <see cref="AssetGraph"/> of how their assets relate, served as <see cref="ManagedAsset"/>s through the same API as
/// the native one. The native asset system still runs for its own tools; its assets are kept aside for what only native
/// code can do (<see cref="NativeOf"/>).
/// </summary>
public static partial class AssetSystem
{
	/// <summary>
	/// Whether the managed asset system answers for the content roots' assets, rather than the native one.
	/// </summary>
	internal static bool IsManaged { get; } = AssetSystemSwitches.Managed;

	/// <summary>
	/// Whether native's asset system does its work (<see cref="AssetSystemSwitches.NativeRuns"/>).
	/// </summary>
	internal static bool NativeAssetSystemRuns { get; } = AssetSystemSwitches.NativeRuns;

	[SkipHotload] internal static AssetIndex Index { get; private set; }
	[SkipHotload] internal static AssetGraph Graph { get; private set; }
	[SkipHotload] static AssetFactsCache facts;

	/// <summary>
	/// The managed assets by path, so each stays the same object as its files change.
	/// </summary>
	[SkipHotload] static readonly ConcurrentDictionary<string, ManagedAsset> managedAssets = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Ids of managed assets start above any native or mount asset's.
	/// </summary>
	static ulong nextManagedId = 1UL << 40;

	/// <summary>
	/// The native asset system's assets, by native index and by absolute path, with the managed system on.
	/// </summary>
	[SkipHotload] static readonly ConcurrentDictionary<ulong, NativeAsset> nativeAssets = new();
	[SkipHotload] static readonly ConcurrentDictionary<string, NativeAsset> nativeByPath = new( StringComparer.OrdinalIgnoreCase );
	[SkipHotload] static readonly HashSet<NativeAsset> nativeQueue = new();

	[SkipHotload] static readonly List<(BaseFileSystem FileSystem, FileWatch Watch)> rootWatches = new();

	/// <summary>
	/// Goes up as files in the content roots change, other than what the content build just published: what starts
	/// the next build.
	/// </summary>
	internal static int ContentEpoch { get; private set; }

	/// <summary>
	/// Files the content build published that the watch hasn't reported yet.
	/// </summary>
	[SkipHotload] static readonly HashSet<string> publishedFiles = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The native asset system's asset for the same file, for what only native code can do. The asset itself if it's
	/// native; null if native has none.
	/// </summary>
	internal static NativeAsset NativeOf( Asset asset )
	{
		if ( asset is NativeAsset native ) return native;
		if ( string.IsNullOrEmpty( asset?.AbsolutePath ) ) return null;

		return nativeByPath.GetValueOrDefault( asset.AbsolutePath );
	}

	/// <summary>
	/// The managed asset for the same file as a native one.
	/// </summary>
	static Asset ManagedOf( uint nativeIndex )
	{
		if ( !nativeAssets.TryGetValue( nativeIndex, out var native ) ) return null;

		var path = native.native.GetAbsolutePath_Transient( AssetLocation_t.Invalid );
		return FindByPath( path );
	}

	static ManagedAsset FindManaged( string path )
	{
		var file = Index?.Find( path );
		if ( file is null ) return null;

		return managedAssets.GetValueOrDefault( file.Path );
	}

	static void InitializeManaged( Project project )
	{
		facts = AssetFactsCache.Load( Path.Combine( project.GetRootPath(), ".sbox", "asset-graph.json" ) );
	}

	/// <summary>
	/// The content roots or the asset types changed: scans the roots again and relates what's there.
	/// </summary>
	internal static void ContentRootsChanged()
	{
		if ( !IsManaged || !IsInitialized || Project.Current is not { } project ) return;

		using var timing = ProfileScope.Open( "AssetSystem.ScanManaged" );
		var stopwatch = System.Diagnostics.Stopwatch.StartNew();

		var types = TypesByExtension();
		Index = new AssetIndex( ManagedRoots( project ), x => types.GetValueOrDefault( x ), ( meta, stamp ) => facts.Get( meta, stamp, AssetFacts.ReadMeta ).Guid ?? Guid.Empty );
		Index.Scan();

		var stores = EditorContentBuild.Roots( project ).Select( x => (x.Path, Path.Combine( x.StateDirectory, "records" )) ).ToList();
		Graph = new AssetGraph( Index, facts, stores, AssetType.ImageFile?.FileExtension ?? "jpg" );
		Graph.Build();
		facts.Save();

		foreach ( var file in Index.All )
		{
			Track( file.Path );
		}

		foreach ( var (path, asset) in managedAssets )
		{
			if ( Index.Find( path ) is null ) asset.IsDeleted = true;
		}

		WatchRoots();
		HasChanges = true;

		log.Info( $"Managed asset index: {Index.All.Count} assets in {Index.Roots.Count} roots, {stopwatch.ElapsedMilliseconds} ms" );
	}

	/// <summary>
	/// Content roots in the order native takes them where they share a path: the engine's, the projects', the project's
	/// cloud and generated files, then the mounted games'.
	/// </summary>
	static List<string> ManagedRoots( Project project )
	{
		var game = EngineFileSystem.Root.GetFullPath( "/" );
		var roots = new List<string>
		{
			Path.Combine( game, "addons", "content", "Assets" ),
			Path.Combine( game, "addons", "citizen", "Assets" ),
			Path.Combine( game, "core" ),
			Path.Combine( game, "addons", "menu", "Assets" ),
		};

		// A tool's assets are its own images, which only Qt loads
		foreach ( var active in Project.All )
		{
			if ( !active.Active || !active.HasAssetsPath() ) continue;
			if ( active.Config.Type == "tool" ) continue;

			roots.Add( active.GetAssetsPath() );
		}

		var sbox = Path.Combine( project.GetRootPath(), ".sbox" );
		roots.Add( Path.Combine( sbox, "cloud" ) );
		roots.AddRange( EditorContentBuild.BuildCloudPaths( project ) );
		roots.Add( Path.Combine( sbox, "transient" ) );

		var mounts = Path.Combine( game, "mounts" );
		if ( !Directory.Exists( mounts ) ) return roots;

		foreach ( var folder in Directory.EnumerateDirectories( mounts ) )
		{
			if ( !Directory.EnumerateFiles( folder, "*.dll" ).Any() ) continue;

			roots.Add( Path.Combine( folder, "Assets" ) );
			roots.Add( Path.Combine( folder, "Mounts" ) );
		}

		return roots;
	}

	/// <summary>
	/// Each extension an asset type has, to the type's primary extension.
	/// </summary>
	static Dictionary<string, string> TypesByExtension()
	{
		var types = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var type in AssetType.All )
		{
			foreach ( var extension in type.FileExtensions )
			{
				types.TryAdd( extension, type.FileExtension );
			}
		}

		return types;
	}

	/// <summary>
	/// Makes or updates the managed asset at a path, as the index has it now, for the next tick to update.
	/// </summary>
	static void Track( string path )
	{
		var file = Index.Find( path );

		if ( !managedAssets.TryGetValue( path, out var asset ) )
		{
			if ( file is null ) return;

			asset = new ManagedAsset( nextManagedId++, file );
			managedAssets[path] = asset;
			allAssets[asset.AssetId] = asset;
		}

		if ( file is null )
		{
			asset.IsDeleted = true;
			HasChanges = true;
			return;
		}

		asset.SetFile( file );
		UpdateQueue.Add( asset );
		HasChanges = true;
	}

	static void WatchRoots()
	{
		foreach ( var (fileSystem, watch) in rootWatches )
		{
			watch.Dispose();
			fileSystem.Dispose();
		}

		rootWatches.Clear();

		foreach ( var root in Index.Roots )
		{
			if ( !Directory.Exists( root ) ) continue;

			var fileSystem = new LocalFileSystem( root );
			var watch = fileSystem.Watch();
			watch.OnChanges += x => FilesChanged( root, x.Changes.ToList() );

			rootWatches.Add( (fileSystem, watch) );
		}
	}

	/// <summary>
	/// Files under a root changed, as root-relative paths.
	/// </summary>
	static void FilesChanged( string root, List<string> files )
	{
		var changed = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var contentChanged = false;

		foreach ( var file in files )
		{
			var path = root + file.TrimStart( '/' );
			changed.UnionWith( Index.Refresh( path ) );

			if ( !publishedFiles.Remove( Path.GetFullPath( path ) ) ) contentChanged = true;
		}

		if ( contentChanged ) ContentEpoch++;
		if ( changed.Count == 0 ) return;

		Graph.Refresh( changed );

		foreach ( var path in changed )
		{
			Track( path );

			if ( managedAssets.TryGetValue( path, out var asset ) && !asset.IsDeleted )
			{
				asset.UpdateInternals();
				NativeAssetProcessor.OnAssetChanged( asset );
			}
		}
	}

	/// <summary>
	/// The content build just published these files: indexed now, as native is told, so what compiled is found before the
	/// watcher tells. Relating them waits for the build to end (<see cref="ContentBuilt"/>).
	/// </summary>
	internal static void BuildOutputsPublished( IReadOnlyList<string> files )
	{
		if ( Index is null ) return;

		foreach ( var file in files )
		{
			publishedFiles.Add( Path.GetFullPath( file ) );

			foreach ( var path in Index.Refresh( file ) )
			{
				Track( path );
			}
		}
	}

	/// <summary>
	/// The content build published: reads the records it wrote, and updates the assets it made children of others.
	/// </summary>
	internal static void ContentBuilt()
	{
		if ( Graph is null ) return;

		Graph.RefreshRecords();
		facts.Save();

		foreach ( var asset in managedAssets.Values )
		{
			if ( asset.IsDeleted ) continue;
			if ( asset.IsTrivialChild == Graph.IsChild( asset.Path ) ) continue;

			UpdateQueue.Add( asset );
			HasChanges = true;
		}
	}

	/// <summary>
	/// A file just made: indexed now rather than when the watcher next tells.
	/// </summary>
	static Asset RegisterManaged( string absoluteFilePath )
	{
		var changed = Index.Refresh( absoluteFilePath );
		if ( changed.Count == 0 ) return null;

		Graph.Refresh( changed );

		foreach ( var path in changed )
		{
			Track( path );
		}

		var asset = FindManaged( absoluteFilePath );
		asset?.UpdateInternals();
		return asset;
	}

	/// <summary>
	/// A native asset turned up: kept aside, and updated on the next tick, which writes a guid native minted to its .meta.
	/// </summary>
	static void NativeAdded( IAsset native )
	{
		var asset = new NativeAsset( native );
		nativeAssets[asset.AssetId] = asset;
		nativeQueue.Add( asset );
		HasChanges = true;
	}

	static void NativeChanged( uint index )
	{
		if ( !nativeAssets.TryGetValue( index, out var asset ) ) return;

		nativeQueue.Add( asset );
		HasChanges = true;
	}

	static void NativeRemoved( uint index )
	{
		if ( !nativeAssets.TryRemove( index, out var asset ) ) return;

		nativeQueue.Remove( asset );
		if ( asset.AbsolutePath is not null ) nativeByPath.TryRemove( asset.AbsolutePath, out _ );
		asset.OnRemoved();
	}

	/// <summary>
	/// Updates the native assets that turned up or changed: their paths, for <see cref="NativeOf"/>.
	/// </summary>
	static void UpdateNative()
	{
		if ( nativeQueue.Count == 0 ) return;

		var queued = nativeQueue.ToArray();
		nativeQueue.Clear();

		Parallel.ForEach( queued, x => x.UpdateInternals() );

		foreach ( var asset in queued )
		{
			if ( !string.IsNullOrEmpty( asset.AbsolutePath ) ) nativeByPath[asset.AbsolutePath] = asset;
		}
	}

	internal static void SaveManaged() => facts?.Save();
}
