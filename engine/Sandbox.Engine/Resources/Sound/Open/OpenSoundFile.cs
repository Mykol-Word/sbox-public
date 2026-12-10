using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// What a compiled sound says about itself beyond its audio: what it was made from, its exact length, the samples its
/// decoder puts first, its loop region, lip-sync and subtitles.
/// </summary>
internal sealed class OpenSoundInfo
{
	/// <summary>
	/// What it was made from, as text that changes when that does.
	/// </summary>
	public string Source { get; set; }

	public int Channels { get; set; }
	public int Rate { get; set; }

	/// <summary>
	/// Its length in sample frames.
	/// </summary>
	public int Samples { get; set; }

	/// <summary>
	/// Sample frames the decoder gives before the sound starts (an MP3 encoder's and decoder's delay).
	/// </summary>
	public int Delay { get; set; }

	/// <summary>
	/// The loop region in sample frames: -1 for no loop, an end of 0 for the sound's end.
	/// </summary>
	public int LoopStart { get; set; } = -1;
	public int LoopEnd { get; set; }

	public JsonNode Visemes { get; set; }
	public JsonNode Subtitles { get; set; }
}

/// <summary>
/// A compiled sound as one open file: an MP3 with an ID3v2 tag, or a 16-bit PCM WAV with a RIFF chunk, either carrying
/// its <see cref="OpenSoundInfo"/> as JSON. Players skip both.
/// </summary>
internal static class OpenSoundFile
{
	/// <summary>
	/// The ID3 frame's description and the RIFF chunk's id the JSON is under.
	/// </summary>
	const string Key = "sbox";

	static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

	/// <summary>
	/// An MP3: an ID3v2.4 tag with one TXXX frame holding the info, then the audio.
	/// </summary>
	public static byte[] WriteMp3( byte[] audio, OpenSoundInfo info )
	{
		// TXXX: UTF-8 (3), the description, a 0, the value
		var text = Encoding.UTF8.GetBytes( JsonSerializer.Serialize( info, JsonOptions ) );
		var description = Encoding.UTF8.GetBytes( Key );
		var frameSize = 1 + description.Length + 1 + text.Length;

		using var stream = new MemoryStream();
		stream.Write( "ID3"u8 );
		stream.Write( [4, 0, 0] );
		stream.Write( Syncsafe( 10 + frameSize ) );
		stream.Write( "TXXX"u8 );
		stream.Write( Syncsafe( frameSize ) );
		stream.Write( [0, 0, 3] );
		stream.Write( description );
		stream.WriteByte( 0 );
		stream.Write( text );
		stream.Write( audio );

		return stream.ToArray();
	}

	/// <summary>
	/// A 16-bit PCM WAV with an "sbox" chunk holding the info before its data.
	/// </summary>
	public static byte[] WriteWav( short[] interleaved, OpenSoundInfo info )
	{
		var text = Encoding.UTF8.GetBytes( JsonSerializer.Serialize( info, JsonOptions ) );
		var padding = text.Length % 2;
		var dataBytes = interleaved.Length * 2;

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );

		writer.Write( "RIFF"u8 );
		writer.Write( 4 + (8 + 16) + (8 + text.Length + padding) + (8 + dataBytes) );
		writer.Write( "WAVE"u8 );

		writer.Write( "fmt "u8 );
		writer.Write( 16 );
		writer.Write( (ushort)1 );
		writer.Write( (ushort)info.Channels );
		writer.Write( info.Rate );
		writer.Write( info.Rate * info.Channels * 2 );
		writer.Write( (ushort)(info.Channels * 2) );
		writer.Write( (ushort)16 );

		writer.Write( Encoding.ASCII.GetBytes( Key ) );
		writer.Write( text.Length );
		writer.Write( text );
		if ( padding != 0 ) writer.Write( (byte)0 );

		writer.Write( "data"u8 );
		writer.Write( dataBytes );
		foreach ( var sample in interleaved )
		{
			writer.Write( sample );
		}

		writer.Flush();
		return stream.ToArray();
	}

	/// <summary>
	/// A compiled sound's info, and where its audio starts (after an MP3's tag; 0 for a WAV, read whole). Null if it has
	/// none.
	/// </summary>
	public static OpenSoundInfo Read( ReadOnlySpan<byte> file, out bool mp3, out int audioStart )
	{
		mp3 = !file.StartsWith( "RIFF"u8 );
		audioStart = 0;

		var json = mp3 ? Id3Text( file, out audioStart ) : WavChunk( file );
		if ( json.IsEmpty ) return null;

		return JsonSerializer.Deserialize<OpenSoundInfo>( json, JsonOptions );
	}

	/// <summary>
	/// The TXXX "sbox" frame's value in an ID3v2.3/2.4 tag at the file's start, and where the tag ends.
	/// </summary>
	static ReadOnlySpan<byte> Id3Text( ReadOnlySpan<byte> file, out int end )
	{
		end = 0;
		if ( file.Length < 10 || !file.StartsWith( "ID3"u8 ) ) return default;

		var version = file[3];
		end = 10 + FromSyncsafe( file[6..10] );
		if ( end > file.Length ) throw new InvalidDataException( "ID3 tag runs past the file's end" );

		var at = 10;
		while ( at + 10 <= end )
		{
			var id = file.Slice( at, 4 );
			var size = version >= 4 ? FromSyncsafe( file.Slice( at + 4, 4 ) ) : BinaryPrimitives.ReadInt32BigEndian( file[(at + 4)..] );
			if ( id[0] == 0 || size <= 0 || at + 10 + size > end ) break;

			var content = file.Slice( at + 10, size );
			at += 10 + size;

			if ( !id.SequenceEqual( "TXXX"u8 ) || content.Length < 2 ) continue;

			// The encoding byte, the description, a 0, the value
			var described = content[1..];
			var zero = described.IndexOf( (byte)0 );
			if ( zero < 0 || !described[..zero].SequenceEqual( Encoding.ASCII.GetBytes( Key ) ) ) continue;

			return described[(zero + 1)..];
		}

		return default;
	}

	static ReadOnlySpan<byte> WavChunk( ReadOnlySpan<byte> file )
	{
		var at = 12;
		while ( at + 8 <= file.Length )
		{
			var size = BinaryPrimitives.ReadInt32LittleEndian( file[(at + 4)..] );
			if ( size < 0 || at + 8 + size > file.Length ) break;

			if ( file.Slice( at, 4 ).SequenceEqual( "sbox"u8 ) ) return file.Slice( at + 8, size );

			at += 8 + size + size % 2;
		}

		return default;
	}

	static byte[] Syncsafe( int value ) => [(byte)(value >> 21 & 0x7F), (byte)(value >> 14 & 0x7F), (byte)(value >> 7 & 0x7F), (byte)(value & 0x7F)];

	static int FromSyncsafe( ReadOnlySpan<byte> bytes ) => bytes[0] << 21 | bytes[1] << 14 | bytes[2] << 7 | bytes[3];
}
