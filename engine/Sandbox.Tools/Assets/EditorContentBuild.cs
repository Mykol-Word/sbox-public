using NativeEngine;
using Sandbox.ContentBuild;
using Sandbox.Engine;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Editor;

/// <summary>
/// The editor's content build, the same pipeline as SboxBuild build-content: one build over its writable roots,
/// so a compile that reads another root's output waits for it. Retail editors consume shipped engine content without
/// rebuilding it. It builds everything at startup and again
/// after files change (the asset system counts changes, the frame tick builds them), which rebuilds whatever a
/// change affects, in order. The asset system compiles single assets itself (a load of a changed one, a tool's
/// compile); their outputs record what they were built from, so the build takes them as they are rather than
/// compiling them again. Compiles run in this process, as a content worker runs them: each on a thread of its own, the
/// main thread doing what they need of it every frame (<see cref="ContentCompilerHost.RunJob"/>).
/// </summary>
internal static class EditorContentBuild
{
	static Project project;
	static bool building;
	static bool pruneOrphans;
	static int builtEpoch = -1;
	static int seenEpoch;
	static int cloudEpoch;
	static int builtCloudEpoch;
	static RealTimeSince sinceChange;
	static RealTimeUntil retryAfter;
	static HashSet<string> current = new( StringComparer.OrdinalIgnoreCase );
	static readonly HashSet<string> failedCloudRefreshes = new( StringComparer.OrdinalIgnoreCase );
	static HashSet<string> sharedOutputs;
	static ResourceCompiler compiler;
	static string compilerKey;
	static Task incrementalBuild;
	static CancellationTokenSource cancellation;

	/// <summary>
	/// Changes usually come in bursts (a save writes several files, a checkout many)
	/// </summary>
	const float Debounce = 0.25f;

	/// <summary>
	/// A build that couldn't run (another build holds a root) tries again after this, not every frame
	/// </summary>
	const float RetryDelay = 2.0f;

	/// <summary>
	/// Compiles at once while the editor is open. Startup, which waits for its build, runs up to as many as SboxBuild does.
	/// </summary>
	const int Jobs = 4;

	/// <summary>
	/// Memory left free beside the compiles: one that runs in the editor's process and fails to allocate ends the editor.
	/// </summary>
	const long MemoryReserve = 3L << 30;

	public static bool IsBuilding => building;

	/// <summary>
	/// Lets the current editor build finish before a scene compiler writes to the same content roots.
	/// </summary>
	internal static Task WaitForCurrentBuild( CancellationToken cancel ) => incrementalBuild?.WaitAsync( cancel ) ?? Task.CompletedTask;

	/// <summary>
	/// Builds everything before the editor opens, waiting for any other build of the same roots.
	/// </summary>
	public static async Task Startup( Project project )
	{
		EditorContentBuild.project = null;
		cancellation?.Cancel();
		if ( incrementalBuild is not null ) await Pumping( incrementalBuild );
		incrementalBuild = null;
		failedCloudRefreshes.Clear();
		cloudEpoch++;

		// ContentBuild has no engine dependency, but its editor tasks must survive play-mode context resets.
		Sandbox.Tasks.ExpirableSynchronizationContext.AllowPersistentTaskMethods( typeof( ContentBuilder ).Assembly );
		EditorContentBuild.project = project;

		await Pumping( Update( true ) );
	}

	/// <summary>
	/// Awaits a build, doing what its compiles need of the main thread meanwhile: the frame doesn't run yet at startup.
	/// </summary>
	static async Task Pumping( Task build )
	{
		while ( !build.IsCompleted )
		{
			ContentCompilerHost.Pump( 5 );
			await Task.Yield();
		}
		await build;
	}

	/// <summary>
	/// Whether the orphan collector must keep this file until its owners are known.
	/// </summary>
	public static bool IsOwned( string path ) => sharedOutputs?.Contains( Path.GetFullPath( path ) ) ?? true;

	/// <summary>
	/// A single asset the user compiles needs the roots this build holds: the build stops once its running compiles are
	/// published, doing what they need of the main thread meanwhile, and starts again by itself afterwards. False if no
	/// build of this editor's holds them, or it can't end from here (called from inside the build's own work, or from an
	/// async continuation, where the build's own can't run).
	/// </summary>
	internal static bool Yield()
	{
		if ( !ThreadSafe.IsMainThread || publishing || ContentCompilerHost.IsPumping || Sandbox.Tasks.ExpirableSynchronizationContext.IsProcessing ) return false;
		if ( !building || incrementalBuild is not { IsCompleted: false } ) return false;

		cancellation?.Cancel();
		RealTimeSince waited = 0;
		while ( building && waited < YieldTimeout )
		{
			ContentCompilerHost.Pump( 5 );
			Sandbox.Tasks.SyncContext.MainThread?.ProcessQueue();
		}

		if ( building ) Log.Warning( $"The content build's running compiles didn't finish within {YieldTimeout}s, so the requested compile can't run yet" );
		return !building;
	}

	const float YieldTimeout = 10.0f;

	/// <summary>
	/// Inside the running build's publication, which goes no further until it returns.
	/// </summary>
	static bool publishing;

	static void Published( IReadOnlyList<string> paths )
	{
		publishing = true;
		try
		{
			IAssetSystem.RegisterBuildOutputs( string.Join( "\n", paths ) );
			AssetSystem.BuildOutputsPublished( paths );
		}
		finally { publishing = false; }
	}

	[EditorEvent.Frame]
	static void Frame()
	{
		if ( project is null ) return;
		if ( building )
		{
			ContentCompilerHost.Pump();
			return;
		}

		if ( pruneOrphans )
		{
			pruneOrphans = false;
			AssetSystem.Tick();
			AssetSystem.DeleteOrphans();
		}

		var epoch = ContentEpoch();
		if ( epoch != seenEpoch )
		{
			seenEpoch = epoch;
			sinceChange = 0;
		}

		if ( (epoch != builtEpoch || cloudEpoch != builtCloudEpoch) && sinceChange > Debounce && retryAfter ) incrementalBuild = Update( false );
	}

	/// <summary>
	/// Goes up as content changes: as the managed asset system's watch sees it with that on, else as native's does.
	/// </summary>
	static int ContentEpoch() => AssetSystem.IsManaged ? AssetSystem.ContentEpoch : IAssetSystem.GetContentChangeEpoch();

	[Event( "package.changed.installed" )]
	static void PackageInstalled( Package _ )
	{
		if ( project is null || project != Project.Current || PreparedProjectRoot( project, Roots( project ) ) is null ) return;
		cloudEpoch++;
		sinceChange = 0;
	}

	/// <summary>
	/// One build over every mounted root, then everything the asset system needs to know about it: each source's
	/// verdict and the files it published, which reloads what's loaded. Nothing compiles itself on load meanwhile.
	/// </summary>
	static async Task Update( bool startup )
	{
		building = true;
		sharedOutputs = null;
		cancellation = new CancellationTokenSource();
		var generation = codeGeneration;
		var cloud = cloudEpoch;
		IAssetSystem.SuspendOnDemandCompiles( true );

		try
		{
			// Changes made before this build (the .meta files asset registration writes) are ones it sees, so count
			// them now rather than when the watcher next delivers them
			IAssetSystem.RunFrame();
			var epoch = ContentEpoch();
			var nativeEpoch = IAssetSystem.GetContentChangeEpoch();

			var roots = Roots( project );
			IReadOnlyList<ContentRoot> cloudRoots = roots;
			if ( !startup && cloud != builtCloudEpoch )
			{
				var projectRoot = PreparedProjectRoot( project, roots );
				cloudRoots = projectRoot is null ? [] : [projectRoot];
			}

			// A single asset compiled by the asset system holds the roots' locks, as this build does
			IAssetSystem.SetContentRootLocks( string.Join( "\n", roots.Select( ContentBuilder.LockFile ) ) );

			string lastCompiled = null;

			var request = new BuildRequest
			{
				Roots = roots,
				ReadOnlyMounts = ReadOnlyMounts( roots ),
				PrepareCloudAssets = cloud != builtCloudEpoch ? async token =>
				{
					foreach ( var root in cloudRoots ) failedCloudRefreshes.Remove( root.StateDirectory );
					await ContentCloudAssets.Fetch( cloudRoots, onRootError: CloudRefreshFailed, token: token );
					return true;
				}
				: null,
				CanPublishCloudAssets = root => !failedCloudRefreshes.Contains( root.StateDirectory ),

				// Compiles of engine assets publish generated textures alongside their source. The open project
				// and its libraries use the project's transient folder.
				OutputRoots = OutputRoots( project ),

				// What each job publishes is known before the next frame runs, so its file events aren't changes
				Published = Published,
				MaxJobs = JobLimit( startup ? ResourceCompiler.DefaultMaxJobs : Jobs ),
				CanStartJob = () => AvailableMemory().Commit > MemoryReserve,

				// Only startup waits for another build, with the splash screen up; the editor never freezes on one
				LockTimeout = startup ? TimeSpan.FromMinutes( 30 ) : TimeSpan.Zero,
				Waiting = startup ? root =>
				{
					EditorSplashScreen.SetMessage( $"Waiting for another content build of {root}" );
					IToolsDll.Current?.Spin();
				}
				: null,
				CompileProgress = startup ? progress =>
				{
					// Progress also comes as compiles start, without a source: keep the last finished one up rather than flicker
					lastCompiled = progress.Compiled ?? lastCompiled;
					EditorSplashScreen.SetMessage( lastCompiled is { } source ? $"Compiled {source} ({progress.Finished}/{progress.Total})" : $"Compiling assets ({progress.Finished}/{progress.Total})" );
				}
				: progress => AssetCompiles.Track( progress, roots ),
			};

			var report = await ContentBuilder.BuildAsync( request, Compiler( request.Mounts ), cancellation.Token );

			Report( report, roots, startup );

			if ( report.Error is not null || report.Cancelled )
			{
				// A lock conflict or hotload retries automatically
				retryAfter = RetryDelay;
				return;
			}

			AssetCompiles.Settle( report, roots );
			Publish( report, nativeEpoch );
			if ( generation == codeGeneration )
			{
				builtEpoch = epoch;
				builtCloudEpoch = cloud;
			}
			pruneOrphans |= report.Changed.Count > 0;

			AssetSystem.ContentBuilt();
		}
		catch ( Exception e )
		{
			Log.Error( e, "Content build failed" );
			retryAfter = RetryDelay;
		}
		finally
		{
			AssetCompiles.Ended();

			cancellation.Dispose();
			cancellation = null;
			IAssetSystem.SuspendOnDemandCompiles( false );
			building = false;
		}
	}

	/// <summary>
	/// Shipped content compiles read but no build here writes: the cloud caches, and the engine's roots in a retail editor.
	/// </summary>
	static List<(string Mod, string Path)> ReadOnlyMounts( List<ContentRoot> roots )
	{
		var mounts = new List<(string Mod, string Path)> { ("cloud", FileSystem.Cloud.GetFullPath( "/" )) };

		foreach ( var root in roots )
		{
			if ( root.CloudAssetsDirectory is not null ) mounts.Add( ($"build_cloud_{root.Mod}", root.CloudAssetsDirectory) );
		}

		if ( !Sandbox.Application.IsRetail ) return mounts;

		foreach ( var engine in ContentRoots.Engine( EngineFileSystem.Root.GetFullPath( "/" ) ) )
		{
			var built = roots.Any( x => string.Equals( x.Path, engine.Path, StringComparison.OrdinalIgnoreCase ) );
			if ( !built ) mounts.Add( (engine.Mod, engine.Path) );
		}

		return mounts;
	}

	static Dictionary<string, string> OutputRoots( Project project ) => new() { ["transient"] = Path.Combine( project.GetRootPath(), ".sbox", "transient" ) };

	/// <summary>
	/// Builds one source now, with whatever it reads that isn't current, as the build of every root would. The main
	/// thread does what the compiles need of it until they're done; a build that's running lets go of the roots first.
	/// Returns whether the source is current afterwards.
	/// </summary>
	internal static bool BuildNow( string source, bool force )
	{
		ThreadSafe.AssertIsMainThread();

		if ( project is null ) return false;
		if ( building && !Yield() ) return false;

		building = true;
		IAssetSystem.SuspendOnDemandCompiles( true );

		// The build runs off the main thread, which may be inside a synchronization context's work and can't resume it. What
		// has to happen on the main thread comes back here, and the build waits for it
		using var mainThreadWork = new BlockingCollection<Action>();
		void OnMainThread( Action work )
		{
			using var done = new ManualResetEventSlim();
			mainThreadWork.Add( () =>
			{
				try { work(); }
				finally { done.Set(); }
			} );
			done.Wait();
		}

		try
		{
			var roots = Roots( project );
			var request = new BuildRequest
			{
				Roots = roots,
				ReadOnlyMounts = ReadOnlyMounts( roots ),
				CanPublishCloudAssets = root => !failedCloudRefreshes.Contains( root.StateDirectory ),
				OutputRoots = OutputRoots( project ),
				Select = [source],
				Force = force,
				Published = paths => OnMainThread( () => Published( paths ) ),
				MaxJobs = JobLimit( Jobs ),
				CanStartJob = () => AvailableMemory().Commit > MemoryReserve,
				LockTimeout = TimeSpan.Zero,
				CompileProgress = progress => OnMainThread( () => AssetCompiles.Track( progress, roots ) ),
			};

			var compiler = Compiler( request.Mounts );
			var build = Task.Run( () => ContentBuilder.BuildAsync( request, compiler ) );
			while ( !build.IsCompleted )
			{
				ContentCompilerHost.Pump( 5 );
				while ( mainThreadWork.TryTake( out var work ) ) work();
			}

			var report = build.GetAwaiter().GetResult();
			if ( report.Error is not null ) Log.Warning( $"{source} wasn't built: {report.Error}" );
			foreach ( var warning in report.Warnings ) Log.Warning( warning );

			var epoch = IAssetSystem.GetContentChangeEpoch();
			foreach ( var built in report.Current )
			{
				IAssetSystem.SetAssetBuiltAt( built, epoch );
				current.Add( built );
			}

			AssetSystem.ContentBuilt();
			return report.Current.Contains( Path.GetFullPath( source ) );
		}
		catch ( Exception e )
		{
			Log.Error( e, $"Building {source} failed" );
			return false;
		}
		finally
		{
			AssetCompiles.Ended();
			IAssetSystem.SuspendOnDemandCompiles( false );
			building = false;
		}
	}

	static readonly Dictionary<string, bool> buildable = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Whether the content build compiles sources with this extension (".vmdl"): a type the engine or managed code compiles.
	/// </summary>
	internal static bool Builds( string extension )
	{
		if ( project is null ) return false;

		lock ( buildable )
		{
			if ( buildable.TryGetValue( extension, out var builds ) ) return builds;

			var roots = Roots( project );
			var mounts = new BuildRequest { Roots = roots, ReadOnlyMounts = ReadOnlyMounts( roots ), OutputRoots = OutputRoots( project ) }.Mounts;
			var kind = Compiler( mounts ).Classify( extension, out _ );

			builds = kind is AssetKind.Compiled or AssetKind.Described;
			buildable[extension] = builds;
			return builds;
		}
	}

	static void CloudRefreshFailed( ContentRoot root, Exception error )
	{
		failedCloudRefreshes.Add( root.StateDirectory );
		Log.Warning( $"Could not refresh cloud assets for {root.Mod}: {error.Message}" );
	}

	/// <summary>
	/// Compiles at once, up to a limit: one per 2 GB beyond the reserve of what is free now, after the editor's own use.
	/// </summary>
	static int JobLimit( int limit )
	{
		var (physical, commit) = AvailableMemory();
		return (int)Math.Clamp( (Math.Min( physical, commit ) - MemoryReserve) / (2L << 30), 1, limit );
	}

	/// <summary>
	/// Physical memory free system wide and commit this process can still make. Unknown, so unlimited, off Windows.
	/// </summary>
	static (long Physical, long Commit) AvailableMemory()
	{
		var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
		if ( !OperatingSystem.IsWindows() || !GlobalMemoryStatusEx( ref status ) ) return (long.MaxValue, long.MaxValue);
		return ((long)status.AvailPhys, (long)status.AvailPageFile);
	}

	[StructLayout( LayoutKind.Sequential )]
	struct MemoryStatusEx
	{
		public uint Length, MemoryLoad;
		public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
	}

	[DllImport( "kernel32.dll" )]
	static extern bool GlobalMemoryStatusEx( ref MemoryStatusEx status );

	static void Publish( BuildReport report, int epoch )
	{
		// Only what's current is the build's to say; why anything else isn't is for a compile of it to find out
		foreach ( var source in report.Current )
			IAssetSystem.SetAssetBuiltAt( source, epoch );

		// No longer current: failed now, gone, or not built here any more (a root was unmounted)
		foreach ( var source in current.Where( x => !report.Current.Contains( x ) ) )
			IAssetSystem.SetAssetBuiltAt( source, -1 );

		current = report.Current;
		sharedOutputs = report.CanCleanSharedOutputs ? report.SharedOutputs : null;

	}

	static void Report( BuildReport report, List<ContentRoot> roots, bool startup )
	{
		if ( startup )
		{
			foreach ( var root in roots )
			{
				int Count( List<string> list ) => list.Count( x => x.StartsWith( $"{root.Mod}:", StringComparison.OrdinalIgnoreCase ) );
				Log.Info( $"Content {root.Mod}: {Count( report.Jobs )} compiles, {Count( report.Failed )} failed, {Count( report.Blocked )} blocked, {Count( report.Adopted )} adopted, {Count( report.Described )} described, {Count( report.Removed )} removed, {Count( report.Unsupported )} unsupported" );
			}
			Log.Info( $"Content build: {report.DescribeMisses} describe misses" );
		}
		else if ( report.Jobs.Count > 0 || report.Removed.Count > 0 || report.Adopted.Count > 0 )
		{
			Log.Info( $"Content build: {report.Jobs.Count} compiles, {report.Adopted.Count} adopted, {report.Failed.Count} failed, {report.Blocked.Count} blocked, {report.Removed.Count} removed" );
		}

		if ( report.Error is not null ) Log.Warning( $"Content wasn't built: {report.Error}" );
		else if ( report.Failed.Count > 0 || report.Blocked.Count > 0 ) Log.Warning( report.Log.ToString() );
		foreach ( var warning in report.Warnings ) Log.Warning( warning );
	}

	/// <summary>
	/// Writable roots in mount order: engine roots in development builds, then libraries and the project.
	/// </summary>
	internal static List<ContentRoot> Roots( Project project ) => ContentRoots.WithProjects(
		Sandbox.Application.IsRetail ? [] : ContentRoots.Engine( EngineFileSystem.Root.GetFullPath( "/" ) ),
		LibrarySystem.All.Select( x => x.Project ).Append( project ).Where( x => x.HasAssetsPath() )
			.Select( x => (x.Config.FullIdent, x.GetAssetsPath(), x.GetRootPath()) ) )
		.Select( x => File.Exists( x.CloudRuntimeManifest )
			? x with { CloudAssetsDirectory = Path.Combine( x.StateDirectory, "cloud" ) }
			: x ).ToList();

	static ContentRoot PreparedProjectRoot( Project project, List<ContentRoot> roots )
	{
		if ( !project.HasAssetsPath() ) return null;
		var path = Path.GetFullPath( project.GetAssetsPath() );
		return roots.FirstOrDefault( x => x.CloudAssetsDirectory is not null && string.Equals( x.Path, path, StringComparison.OrdinalIgnoreCase ) );
	}

	internal static IEnumerable<string> BuildCloudPaths( Project project )
	{
		if ( project is null ) yield break;
		foreach ( var path in Roots( project ).Select( x => x.CloudAssetsDirectory ).OfType<string>() )
		{
			try
			{
				// Mount the empty directory now so startup can refill a cleared cache in place.
				if ( !Directory.Exists( path ) ) Directory.CreateDirectory( path );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				Log.Warning( $"Could not mount cloud cache {path}: {e.Message}" );
				continue;
			}
			yield return path;
		}
	}

	/// <summary>
	/// Hotloads so far: a hotload cancels a build that's running (none happens during a managed compile), and the next runs
	/// the new code.
	/// </summary>
	static int codeGeneration;

	/// <summary>
	/// The compiler for these mounts and the code the editor has loaded now, which runs each job in this process.
	/// Adopting what's built, and questions about the compilers, are answered here.
	/// </summary>
	static ResourceCompiler Compiler( IReadOnlyList<(string Mod, string Path)> mounts )
	{
		var key = string.Join( "\n", mounts.Select( x => $"{x.Mod}|{x.Path}" ).Append( $"{codeGeneration}" ) );
		if ( key == compilerKey ) return compiler;

		compilerKey = key;

		// With the managed asset system, managed code compiles sounds when they load and when they're published
		var types = new AssetTypeTable( EngineFileSystem.Root.GetFullPath( "bin/assettypes.txt" ) );
		if ( AssetSystem.IsManaged ) types.Leave( OpenSounds.SourceExtensions );

		compiler = new ResourceCompiler( null, types, mounts, null )
		{
			InProcess = ( mode, source, input, staging, report, args ) => ContentCompilerHost.RunJob( mode, source, input, staging, report, args ),
		};
		return compiler;
	}

	/// <summary>
	/// Code changed (compilers and resource types may have come or gone): the next build runs with it.
	/// Code alone doesn't trigger a build or retry failed assets. New asset types are registered by ToolsDll, which
	/// counts any newly recognized sources as content changes; sources compiled from now on run the new code.
	/// </summary>
	[EditorEvent.Hotload]
	static void CodeChanged()
	{
		codeGeneration++;
		lock ( buildable ) buildable.Clear();
		if ( incrementalBuild is { IsCompleted: false } ) cancellation?.Cancel();
	}

	// The file watcher can start the build for a scene's outputs after the compile window reports completion.
	[Event( "scene.compile.finished" )]
	static void SceneCompileFinished( string name, string status, string detail )
	{
		sinceChange = 0;
	}

	[Event( "app.exit" )]
	static void Shutdown()
	{
		// A build left unfinished is finished by the next one (a publication it interrupted rolls back), but compiles
		// running in this process finish before the engine they run in shuts down
		project = null;
		cancellation?.Cancel();
		ContentCompilerHost.WaitForJobs();
		incrementalBuild = null;
	}
}
