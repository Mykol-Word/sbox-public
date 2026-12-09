using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Editor;

/// <summary>
/// <see cref="FileFacts"/> by absolute file path, saved as JSON between editor sessions. What was read from a file is used
/// again while its size and write time stay the same, so a session only reads the files that changed since the last.
/// </summary>
internal sealed class AssetFactsCache
{
	const int Version = 1;

	sealed class Saved
	{
		public int Version { get; set; }
		public Dictionary<string, FileFacts> Files { get; set; }
	}

	static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

	readonly string file;
	readonly ConcurrentDictionary<string, FileFacts> known;

	/// <summary>
	/// The files asked about this session: what's saved, so files that are gone drop out.
	/// </summary>
	readonly ConcurrentDictionary<string, FileFacts> used = new( StringComparer.OrdinalIgnoreCase );

	int reads;

	AssetFactsCache( string file, Dictionary<string, FileFacts> files )
	{
		this.file = file;
		known = new( files, StringComparer.OrdinalIgnoreCase );
	}

	/// <summary>
	/// The cache saved at <paramref name="file"/>, or an empty one if there's none or it can't be read.
	/// </summary>
	public static AssetFactsCache Load( string file )
	{
		try
		{
			if ( File.Exists( file ) )
			{
				var saved = JsonSerializer.Deserialize<Saved>( File.ReadAllBytes( file ), Json );
				if ( saved?.Version == Version && saved.Files is not null )
					return new AssetFactsCache( file, saved.Files );
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or JsonException )
		{
			Log.Warning( $"Couldn't read the asset cache {file}: {e.Message}" );
		}

		return new AssetFactsCache( file, [] );
	}

	/// <summary>
	/// What <paramref name="read"/> makes of a file, read again only if the file changed. A file that can't be read now has
	/// no facts; one that isn't well formed has none until it changes.
	/// </summary>
	public FileFacts Get( string path, DiskStamp stamp, Func<string, FileFacts> read )
	{
		if ( known.TryGetValue( path, out var facts ) && facts.Size == stamp.Size && facts.Time == stamp.Time )
		{
			used[path] = facts;
			return facts;
		}

		try
		{
			facts = read( path );
		}
		catch ( Exception e ) when ( e is JsonException or InvalidDataException )
		{
			facts = FileFacts.None;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return FileFacts.None;
		}

		facts.Size = stamp.Size;
		facts.Time = stamp.Time;

		known[path] = facts;
		used[path] = facts;
		Interlocked.Increment( ref reads );
		return facts;
	}

	/// <summary>
	/// Writes the files asked about since loading, if any had to be read.
	/// </summary>
	public void Save()
	{
		if ( Interlocked.Exchange( ref reads, 0 ) == 0 ) return;

		var saved = new Saved { Version = Version, Files = new( used, StringComparer.OrdinalIgnoreCase ) };

		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			File.WriteAllBytes( file + ".tmp", JsonSerializer.SerializeToUtf8Bytes( saved, Json ) );
			File.Move( file + ".tmp", file, true );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Couldn't save the asset cache {file}: {e.Message}" );
		}
	}
}
