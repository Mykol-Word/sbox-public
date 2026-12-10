using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// Sounds compiled by managed code (<see cref="SoundCompile"/>) instead of native's compiler: a sound's source and its
/// .meta made into an <see cref="OpenSoundFile"/> named <c>&lt;source&gt;.snd</c>, used again while they're the same.
/// The editor makes them in the project's transient files when a sound loads (and when it's published); a game uses
/// the shipped ones.
/// </summary>
internal static class OpenSounds
{
	/// <summary>
	/// Goes up when the compile changes, so sounds compiled the old way are compiled again.
	/// </summary>
	const int CompileVersion = 2;

	/// <summary>
	/// The source files a sound is compiled from, in the order they're looked for.
	/// </summary>
	public static readonly string[] SourceExtensions = [".wav", ".mp3", ".ogg"];

	/// <summary>
	/// Where compiled sounds are written: the project's transient files in the editor, none elsewhere.
	/// </summary>
	public static BaseFileSystem Cache { get; set; }

	/// <summary>
	/// Whether these are used over native's compiled sounds where both are there (the editor with -managedassets). Else
	/// they're used where native's aren't.
	/// </summary>
	public static bool Preferred { get; set; }

	/// <summary>
	/// The .vsnd paths of the sounds made here, which a change to their source or .meta makes again.
	/// </summary>
	static readonly HashSet<string> made = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A compiled sound's path: its source's, then ".snd" (not a sound source's extension, so nothing takes it for one).
	/// </summary>
	public static string CompiledPath( string source ) => $"{source}.snd";

	/// <summary>
	/// Whether this is a sound source compiled here.
	/// </summary>
	public static bool IsSource( string path ) => Array.IndexOf( SourceExtensions, Path.GetExtension( path ).ToLowerInvariant() ) >= 0;

	/// <summary>
	/// After a file changes: a sound made here from it (its source, or the source's .meta) is stopped and dropped, so
	/// the next load compiles it again.
	/// </summary>
	public static void Hotload( string path )
	{
		var source = path.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) ? path[..^5] : path;
		if ( !IsSource( source ) ) return;

		var vsnd = Path.ChangeExtension( Resource.FixPath( source ), ".vsnd" );
		if ( !made.Remove( vsnd ) ) return;

		SoundFile.Forget( vsnd );
	}

	/// <summary>
	/// The sound a .vsnd path names, built from its compiled form: compiled now if this is the editor and it's missing or
	/// out of date. Null where there's none and none can be made, or its settings aren't compiled by managed code yet:
	/// native's is loaded then.
	/// </summary>
	public static SoundFile Load( BaseFileSystem fileSystem, string vsnd )
	{
		if ( !Preferred && fileSystem.FileExists( vsnd + "_c" ) ) return null;

		var compiled = Compiled( fileSystem, vsnd );
		if ( compiled is null ) return null;

		var samples = SoundCompile.Samples( compiled, out var info );
		if ( samples is null ) return null;

		var pcm = new byte[samples.Length * 2];
		Buffer.BlockCopy( samples, 0, pcm, 0, pcm.Length );

		var sound = SoundFile.Create( vsnd, pcm, info.Channels, (uint)info.Rate, 0, (uint)info.Samples, info.Samples / (float)info.Rate, info.LoopStart, info.LoopEnd );
		if ( sound is null ) return null;

		sound.SetTracks( Read<List<VisemeFrame>>( info.Visemes ), Read<List<SubtitleTrack.Word>>( info.Subtitles ) );
		made.Add( Resource.FixPath( vsnd ) );

		return sound;
	}

	/// <summary>
	/// The compiled sound's bytes: the editor's, made from the source if it's missing or out of date; else a shipped one.
	/// </summary>
	static byte[] Compiled( BaseFileSystem fileSystem, string vsnd )
	{
		var source = SourceOf( fileSystem, vsnd );
		if ( source is not null && Cache is not null ) return Prepare( fileSystem, source );

		foreach ( var extension in SourceExtensions )
		{
			var shipped = CompiledPath( Path.ChangeExtension( vsnd, extension ) );
			if ( fileSystem.FileExists( shipped ) ) return fileSystem.ReadAllBytes( shipped ).ToArray();
		}

		return null;
	}

	/// <summary>
	/// The source file a .vsnd is compiled from, or null if it isn't there.
	/// </summary>
	public static string SourceOf( BaseFileSystem fileSystem, string vsnd )
	{
		foreach ( var extension in SourceExtensions )
		{
			var source = Path.ChangeExtension( vsnd, extension );
			if ( fileSystem.FileExists( source ) ) return source;
		}

		return null;
	}

	/// <summary>
	/// A source's compiled sound, compiled and kept now unless one made from the same source and .meta is there. Null
	/// if it can't be. Off the main thread is fine.
	/// </summary>
	public static byte[] Prepare( BaseFileSystem fileSystem, string source )
	{
		var bytes = fileSystem.ReadAllBytes( source ).ToArray();
		var meta = fileSystem.FileExists( source + ".meta" ) ? fileSystem.ReadAllBytes( source + ".meta" ).ToArray() : null;
		var key = $"{CompileVersion}:{Hash( bytes )}:{(meta is null ? "-" : Hash( meta ))}";

		var path = CompiledPath( source );
		if ( fileSystem.FileExists( path ) )
		{
			var kept = fileSystem.ReadAllBytes( path ).ToArray();
			if ( IsMadeFrom( kept, key ) ) return kept;
		}

		byte[] compiled;
		try
		{
			compiled = SoundCompile.Compile( bytes, Path.GetExtension( source ), SoundCompileSettings.Read( meta ), key );
		}
		catch ( Exception e )
		{
			Log.Warning( $"{source} couldn't be compiled: {e.Message}" );
			return null;
		}

		if ( Cache is not null )
		{
			var folder = Path.GetDirectoryName( path );
			if ( !string.IsNullOrEmpty( folder ) ) Cache.CreateDirectory( folder );
			Cache.WriteAllBytes( path, compiled );
		}

		return compiled;
	}

	static bool IsMadeFrom( byte[] compiled, string key )
	{
		try
		{
			return OpenSoundFile.Read( compiled, out _, out _ )?.Source == key;
		}
		catch ( Exception e ) when ( e is InvalidDataException or System.Text.Json.JsonException )
		{
			return false;
		}
	}

	static T Read<T>( JsonNode node ) where T : class => node is null ? null : Json.FromNode<T>( node );

	static string Hash( byte[] bytes ) => Convert.ToHexString( SHA256.HashData( bytes ) );
}
