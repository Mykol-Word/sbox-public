using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// A sound's compile settings, from its source's .meta (the sound inspector's): the loop region in seconds, processing,
/// the sample rate (0 keeps the source's) and compression.
/// </summary>
internal sealed class SoundCompileSettings
{
	public bool Loop { get; set; }
	public float Start { get; set; }

	/// <summary>
	/// The loop's end in seconds; 0 is the sound's end.
	/// </summary>
	public float End { get; set; }

	public bool ForceMono { get; set; }
	public bool TrimSilence { get; set; }
	public bool Normalize { get; set; }

	/// <summary>
	/// In decibels.
	/// </summary>
	public float Gain { get; set; }

	public int Rate { get; set; }
	public bool Compress { get; set; } = true;

	/// <summary>
	/// In kilobits a second.
	/// </summary>
	public int Bitrate { get; set; } = 192;

	public JsonNode Visemes { get; set; }
	public JsonNode Subtitles { get; set; }

	static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, AllowTrailingCommas = true };

	/// <summary>
	/// The settings a .meta holds, the defaults for none.
	/// </summary>
	public static SoundCompileSettings Read( byte[] meta )
	{
		if ( meta is null || meta.Length == 0 ) return new SoundCompileSettings();

		return JsonSerializer.Deserialize<SoundCompileSettings>( meta, JsonOptions ) ?? new SoundCompileSettings();
	}
}

/// <summary>
/// Sounds compiled by managed code: the source decoded by the engine's decoders, its settings applied, then encoded as an
/// MP3 by LAME or kept as 16-bit PCM, in an <see cref="OpenSoundFile"/>.
/// </summary>
internal static class SoundCompile
{
	/// <summary>
	/// The sound's compiled file. Throws <see cref="NotSupportedException"/> for a setting it doesn't do (normalizing and
	/// trimming silence, whose native meaning isn't known yet) and for more than two channels compressed.
	/// </summary>
	/// <param name="source">The source file: WAV, MP3 or Ogg Vorbis.</param>
	/// <param name="extension">Its extension, with the dot.</param>
	/// <param name="settings">From its .meta.</param>
	/// <param name="sourceKey">What it's made from, as text (<see cref="OpenSoundInfo.Source"/>).</param>
	public static byte[] Compile( byte[] source, string extension, SoundCompileSettings settings, string sourceKey )
	{
		if ( settings.Normalize ) throw new NotSupportedException( "Normalizing a sound isn't done by managed code yet" );
		if ( settings.TrimSilence ) throw new NotSupportedException( "Trimming a sound's silence isn't done by managed code yet" );

		var data = Decode( source, extension );

		// Native keeps an MP3 as it is unless something has to change its samples
		if ( settings.Compress && IsMp3( extension ) && !ChangesSamples( settings, (int)data.SampleRate ) )
			return PassThrough( source, data, settings, sourceKey );

		var channels = (int)data.Channels;
		var rate = (int)data.SampleRate;
		var samples = ToFloats( data );

		if ( settings.Gain != 0 ) Scale( samples, MathF.Pow( 10, settings.Gain / 20 ) );

		if ( settings.ForceMono && channels > 1 )
		{
			samples = Mix( samples, channels );
			channels = 1;
		}

		// Native's compiled sounds are at the mixer's rate whatever the source's or the setting's: a lower setting
		// band-limits the sound, which then goes to the mixer's rate
		var sourceRate = rate;
		if ( settings.Rate > 0 && settings.Rate < rate )
		{
			samples = Resampler.Resample( samples, channels, rate, settings.Rate );
			rate = settings.Rate;
		}

		if ( rate != MixerRate )
		{
			samples = Resampler.Resample( samples, channels, rate, MixerRate );
			rate = MixerRate;
		}

		var info = new OpenSoundInfo
		{
			Source = sourceKey,
			Channels = channels,
			Rate = rate,
			Samples = samples.Length / channels,
			Visemes = settings.Visemes,
			Subtitles = settings.Subtitles,
		};

		SetLoop( info, settings, data, sourceRate );

		if ( !settings.Compress ) return OpenSoundFile.WriteWav( ToShorts( samples ), info );
		if ( channels > 2 ) throw new NotSupportedException( $"An MP3 has one or two channels, not {channels}" );

		var (left, right) = Split( samples, channels );
		var mp3 = Lame.Encode( left, right, rate, settings.Bitrate, out var encoderDelay );
		info.Delay = encoderDelay + DecoderDelay;

		return OpenSoundFile.WriteMp3( mp3, info );
	}

	/// <summary>
	/// The rate the engine mixes at, which every compiled sound is at.
	/// </summary>
	const int MixerRate = 48000;

	/// <summary>
	/// The sample frames an MP3 decoder gives before the encoder's first: its synthesis filter's delay.
	/// </summary>
	const int DecoderDelay = 529;

	/// <summary>
	/// A compiled sound's samples, 16-bit and interleaved, exactly its length (an MP3's delay skipped, its padding left
	/// off), and its info. Null if it isn't one.
	/// </summary>
	public static short[] Samples( byte[] compiled, out OpenSoundInfo info )
	{
		info = OpenSoundFile.Read( compiled, out var mp3, out var audioStart );
		if ( info is null ) return null;

		var data = mp3 ? SoundData.FromMP3( compiled.AsSpan( audioStart ) ) : SoundData.FromWav( compiled );
		var decoded = ToShorts( ToFloats( data ) );

		var samples = new short[info.Samples * info.Channels];
		var skip = info.Delay * info.Channels;
		var available = Math.Clamp( decoded.Length - skip, 0, samples.Length );
		decoded.AsSpan( skip, available ).CopyTo( samples );

		return samples;
	}

	static bool IsMp3( string extension ) => extension.Equals( ".mp3", StringComparison.OrdinalIgnoreCase );

	static bool ChangesSamples( SoundCompileSettings settings, int rate )
	{
		return settings.Gain != 0 || settings.ForceMono || settings.Rate > 0 && settings.Rate < rate;
	}

	/// <summary>
	/// An MP3 source's own audio, its tag replaced by ours: its length is what its decoder gives.
	/// </summary>
	static byte[] PassThrough( byte[] source, SoundData data, SoundCompileSettings settings, string sourceKey )
	{
		var info = new OpenSoundInfo
		{
			Source = sourceKey,
			Channels = data.Channels,
			Rate = (int)data.SampleRate,
			Samples = (int)data.SampleCount,
			Visemes = settings.Visemes,
			Subtitles = settings.Subtitles,
		};

		SetLoop( info, settings, data, (int)data.SampleRate );
		return OpenSoundFile.WriteMp3( source.AsSpan( Id3Length( source ) ).ToArray(), info );
	}

	/// <summary>
	/// The bytes of an ID3v2 tag at a file's start, or 0 with none.
	/// </summary>
	static int Id3Length( byte[] file )
	{
		if ( file.Length < 10 || file[0] != 'I' || file[1] != 'D' || file[2] != '3' ) return 0;

		var footer = (file[5] & 0x10) != 0 ? 10 : 0;
		var size = file[6] << 21 | file[7] << 14 | file[8] << 7 | file[9];
		return Math.Min( 10 + size + footer, file.Length );
	}

	static SoundData Decode( byte[] source, string extension )
	{
		if ( extension.Equals( ".wav", StringComparison.OrdinalIgnoreCase ) ) return SoundData.FromWav( source );
		if ( extension.Equals( ".mp3", StringComparison.OrdinalIgnoreCase ) ) return SoundData.FromMP3( source );
		if ( extension.Equals( ".ogg", StringComparison.OrdinalIgnoreCase ) ) return SoundData.FromOGG( source );

		throw new NotSupportedException( $"Sounds from {extension} aren't compiled by managed code yet" );
	}

	/// <summary>
	/// The loop region in output sample frames: the settings' (seconds), else a WAV's own (its cue chunk's), else none.
	/// </summary>
	static void SetLoop( OpenSoundInfo info, SoundCompileSettings settings, SoundData data, int sourceRate )
	{
		if ( settings.Loop )
		{
			info.LoopStart = Math.Clamp( (int)MathF.Round( settings.Start * info.Rate ), 0, info.Samples );
			info.LoopEnd = settings.End > 0 ? Math.Clamp( (int)MathF.Round( settings.End * info.Rate ), 0, info.Samples ) : 0;
			return;
		}

		if ( data.LoopStart < 0 ) return;

		// The source's own loop, in its rate
		info.LoopStart = (int)((long)data.LoopStart * info.Rate / sourceRate);
		info.LoopEnd = data.LoopEnd > 0 ? (int)((long)data.LoopEnd * info.Rate / sourceRate) : 0;
	}

	/// <summary>
	/// Decoded PCM as floats from -1 to 1: 8-bit unsigned, 16, 24 or 32-bit signed, or 32-bit float.
	/// </summary>
	static float[] ToFloats( SoundData data )
	{
		var pcm = data.PCMData;
		var bytes = data.BitsPerSample / 8;
		var floats = new float[pcm.Length / bytes];

		for ( var i = 0; i < floats.Length; i++ )
		{
			var at = i * bytes;
			floats[i] = bytes switch
			{
				1 => (pcm[at] - 128) / 128f,
				2 => BitConverter.ToInt16( pcm, at ) / 32768f,
				3 => (pcm[at] << 8 | pcm[at + 1] << 16 | pcm[at + 2] << 24) / 2147483648f,
				_ when data.Format == 3 => BitConverter.ToSingle( pcm, at ),
				_ => BitConverter.ToInt32( pcm, at ) / 2147483648f,
			};
		}

		return floats;
	}

	static short[] ToShorts( float[] samples )
	{
		var shorts = new short[samples.Length];
		for ( var i = 0; i < samples.Length; i++ )
		{
			shorts[i] = (short)Math.Clamp( MathF.Round( samples[i] * 32767 ), -32768, 32767 );
		}

		return shorts;
	}

	/// <summary>
	/// Interleaved samples as a left and a right channel, or a left only for one channel.
	/// </summary>
	static (short[] Left, short[] Right) Split( float[] samples, int channels )
	{
		var shorts = ToShorts( samples );
		if ( channels == 1 ) return (shorts, null);

		var frames = shorts.Length / 2;
		var left = new short[frames];
		var right = new short[frames];

		for ( var i = 0; i < frames; i++ )
		{
			left[i] = shorts[i * 2];
			right[i] = shorts[i * 2 + 1];
		}

		return (left, right);
	}

	static void Scale( float[] samples, float gain )
	{
		for ( var i = 0; i < samples.Length; i++ )
		{
			samples[i] *= gain;
		}
	}

	/// <summary>
	/// Every channel averaged into one.
	/// </summary>
	static float[] Mix( float[] samples, int channels )
	{
		var mixed = new float[samples.Length / channels];

		for ( var frame = 0; frame < mixed.Length; frame++ )
		{
			var sum = 0f;
			for ( var c = 0; c < channels; c++ )
			{
				sum += samples[frame * channels + c];
			}

			mixed[frame] = sum / channels;
		}

		return mixed;
	}
}
