using System;

namespace Editor;

/// <summary>
/// An asset of the managed asset system: files in the content roots as the <see cref="AssetIndex"/> found them, related
/// to other assets by the <see cref="AssetGraph"/> and compiled by the editor's content build. What only native code can
/// do (native tools, previews of native types, edit info, in-memory replacements) goes to the native asset system's
/// asset for the same file (<see cref="AssetSystem.NativeOf"/>).
/// </summary>
[SkipHotload]
internal sealed class ManagedAsset : Asset
{
	/// <summary>
	/// The files as the index last found them.
	/// </summary>
	internal IndexedAsset File { get; private set; }

	internal ManagedAsset( ulong id, IndexedAsset file )
	{
		AssetId = id;
		SetFile( file );
	}

	/// <summary>
	/// Takes its files as the index has them now: its paths, type and guid. On the main thread, where asset types change.
	/// </summary>
	internal void SetFile( IndexedAsset file )
	{
		File = file;

		AssetType = AssetType.FromExtension( file.Type );
		Guid = file.Guid;
		Path = file.Path;
		RelativePath = file.RelativePath;
		Name = System.IO.Path.GetFileNameWithoutExtension( RelativePath );
		AbsolutePath = file.Primary;
		AbsoluteSourcePath = file.Source;
		AbsoluteCompiledPath = file.Compiled;
		IsDeleted = false;
	}

	/// <summary>
	/// What comes from beyond its own files: the graph, the cloud packages and its tags.
	/// </summary>
	internal override void UpdateInternals()
	{
		IsTrivialChild = AssetSystem.Graph.IsChild( Path );
		Package = AssetSystem.CloudDirectory?.FindPackage( AbsolutePath, RelativePath );

		LoadUserTags();
		UpdateAutoTags();
	}

	/// <summary>
	/// It has a source the content build compiles.
	/// </summary>
	public override bool CanRecompile
	{
		get
		{
			if ( File.Source is null ) return false;

			return EditorContentBuild.Builds( System.IO.Path.GetExtension( File.Source ) );
		}
	}

	public override bool HasSourceFile => File.Source is not null;

	public override bool HasCompiledFile => File.Compiled is not null;

	/// <summary>
	/// It has a compiled file the resource system loads: a shader's and a map's are their own systems'.
	/// </summary>
	public override bool IsCompiled
	{
		get
		{
			if ( File.Compiled is null ) return false;
			if ( AssetType == AssetType.Shader ) return false;

			return File.Compiled.EndsWith( "_c", StringComparison.OrdinalIgnoreCase );
		}
	}

	/// <summary>
	/// Nothing to compile, or its compiled file is there and its last compile still holds by the content build's record.
	/// A map compiles in Hammer: its .vpk being there is all that's known.
	/// </summary>
	public override bool IsCompiledAndUpToDate
	{
		get
		{
			if ( AssetType == AssetType.MapFile ) return File.Compiled is not null;
			if ( !CanRecompile ) return true;
			if ( File.Compiled is null || IsCompileFailed ) return false;

			return AssetSystem.Graph.IsCurrent( Path );
		}
	}

	public override bool IsCompileFailed => File.Source is not null && AssetCompiles.IsFailing( File.Source );

	/// <summary>
	/// Builds it through the content build, with what it reads that isn't current. Everything if <paramref name="full"/>.
	/// </summary>
	public override bool Compile( bool full )
	{
		ThreadSafe.AssertIsMainThread();

		if ( AssetType == AssetType.Shader )
		{
			EditorEvent.Run( "compile.shader", Path );
			return true;
		}

		if ( !CanRecompile ) return false;

		return EditorContentBuild.BuildNow( File.Source, force: full );
	}

	/// <summary>
	/// Compiled if it changed, unless the content build is running, which builds it.
	/// </summary>
	internal override bool EnsureCurrentForLoad()
	{
		if ( EditorContentBuild.IsBuilding ) return true;
		if ( IsCompiledAndUpToDate ) return true;

		return Compile( false );
	}

	public override ValueTask<bool> CompileIfNeededAsync( float timeout = 30.0f )
	{
		if ( IsCompiled || !CanRecompile ) return ValueTask.FromResult( false );

		return ValueTask.FromResult( Compile( true ) );
	}

	public override string GetCompiledFile( bool absolute = false ) => RootRelative( File.Compiled, absolute );

	public override string GetSourceFile( bool absolute = false ) => RootRelative( File.Source, absolute );

	string RootRelative( string file, bool absolute )
	{
		if ( file is null || absolute ) return file;

		return file[File.Root.Length..].ToLowerInvariant();
	}

	public override List<Asset> GetReferences( bool deep ) => Assets( AssetSystem.Graph.References( Path, deep ) );

	public override List<Asset> GetDependants( bool deep ) => Assets( AssetSystem.Graph.Dependants( Path, deep ) );

	public override List<Asset> GetParents( bool deep ) => Assets( AssetSystem.Graph.Parents( Path, deep ) );

	public override List<Asset> GetCompileInputs() => Assets( AssetSystem.Graph.CompileInputs( Path ) );

	static List<Asset> Assets( List<string> paths )
	{
		var assets = new List<Asset>( paths.Count );

		foreach ( var path in paths )
		{
			var asset = AssetSystem.FindByPath( path );
			if ( asset is not null ) assets.Add( asset );
		}

		return assets;
	}

	/// <summary>
	/// A compiled asset's .meta, and a model's meshes (.fbx, .lxo): the files its compile read that don't compile themselves.
	/// </summary>
	public override List<string> GetAdditionalContentFiles()
	{
		var files = new List<string>();
		if ( !HasCompiledFile && !CanRecompile ) return files;

		if ( File.Meta is not null ) files.Add( File.Meta );

		if ( AssetType != AssetType.Model ) return files;

		foreach ( var input in AssetSystem.Graph.Inputs( Path ) )
		{
			if ( input.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( AssetSystem.FindByPath( input ) is { HasCompiledFile: true } ) continue;

			files.Add( input );
		}

		return files;
	}

	public override List<string> GetAdditionalGameFiles() => AssetSystem.Graph.GameFiles( Path );

	/// <summary>
	/// For an asset another compile made, with no source of its own: the files its compile read.
	/// </summary>
	public override List<string> GetInputDependencies()
	{
		if ( File.Source is not null ) return [];

		return AssetSystem.Graph.Inputs( Path );
	}

	public override List<string> GetUnrecognizedReferencePaths() => AssetSystem.Graph.Unrecognized( Path );

	public override void OpenInEditor( string nativeEditor = null )
	{
		if ( AssetType == AssetType.Shader )
		{
			EditorEvent.Run( "open.shader", AbsolutePath );
			return;
		}

		if ( nativeEditor == null && IAssetEditor.OpenInEditor( this, out _ ) )
		{
			return;
		}

		AssetSystem.NativeOf( this )?.OpenInNativeTool( nativeEditor );
	}

	public override void RecordOpened()
	{
		LastOpened = DateTime.Now;
		AssetSystem.NativeOf( this )?.RecordOpened();
	}

	/// <summary>
	/// Edit info its last compile wrote, by its content build record. Without one, native reads it from the compiled
	/// file while native's asset system runs; with that off, there's none.
	/// </summary>
	public override string FindStringEditInfo( string name )
	{
		var recorded = AssetSystem.Graph.EditInfo( Path, name );
		if ( recorded is not null ) return recorded;

		if ( !AssetSystem.NativeAssetSystemRuns ) return null;

		return AssetSystem.NativeOf( this )?.FindStringEditInfo( name );
	}

	internal override int FindIntEditInfo( string name )
	{
		var recorded = AssetSystem.Graph.EditInfo( Path, name );
		if ( recorded is not null ) return int.TryParse( recorded, out var value ) ? value : 0;

		if ( !AssetSystem.NativeAssetSystemRuns ) return 0;

		return AssetSystem.NativeOf( this )?.FindIntEditInfo( name ) ?? 0;
	}

	public override Model GetPreviewModel() => AssetSystem.NativeOf( this )?.GetPreviewModel();

	public override bool SetInMemoryReplacement( string sourceData ) => AssetSystem.NativeOf( this )?.SetInMemoryReplacement( sourceData ) ?? false;

	public override void ClearInMemoryReplacement() => AssetSystem.NativeOf( this )?.ClearInMemoryReplacement();

	internal override void Uncache() => AssetSystem.NativeOf( this )?.Uncache();

	internal override Task<bool> CacheAsync()
	{
		if ( AssetType.IsGameResource ) return Task.FromResult( true );

		return AssetSystem.NativeOf( this )?.CacheAsync() ?? Task.FromResult( false );
	}
}
