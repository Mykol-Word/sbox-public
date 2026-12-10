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

	/// <summary>
	/// What trimming takes for silence: below this on every channel, in decibels of full scale.
	/// </summary>
	public float TrimThreshold { get; set; } = -60;

	/// <summary>
	/// What trimming leaves of the silence at each end, in milliseconds.
	/// </summary>
	public float TrimPadMs { get; set; }

	/// <summary>
	/// To <see cref="Loudness.Target"/>, instead of the gain.
	/// </summary>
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
	/// The sound's compiled file, made in native's order: silence trimmed, the gain, mono, the rate, then normalized.
	/// </summary>
	/// <param name="source">The source file: WAV, MP3 or Ogg Vorbis.</param>
	/// <param name="extension">Its extension, with the dot.</param>
	/// <param name="settings">From its .meta.</param>
	/// <param name="sourceKey">What it's made from, as text (<see cref="OpenSoundInfo.Source"/>).</param>
	public static byte[] Compile( byte[] source, string extension, SoundCompileSettings settings, string sourceKey )
	{
		var data = Decode( source, extension );

		// Native keeps an MP3 as it is unless something has to change its samples
		if ( settings.Compress && IsMp3( extension ) && !ChangesSamples( settings, (int)data.SampleRate ) )
			return PassThrough( source, data, settings, sourceKey );

		var channels = (int)data.Channels;
		var rate = (int)data.SampleRate;
		var samples = ToFloats( data );

		if ( settings.TrimSilence ) samples = Trim( samples, channels, rate, settings );
		if ( settings.Gain != 0 ) Scale( samples, MathF.Pow( 10, settings.Gain / 20 ) );

		if ( settings.ForceMono && channels > 1 )
		{
			samples = Mix( samples, channels );
			channels = 1;
		}

		// A lower setting band-limits the sound; native's compressed ones then go to the mixer's rate, its PCM ones stay
		var sourceRate = rate;
		if ( settings.Rate > 0 && settings.Rate < rate )
		{
			samples = Resampler.Resample( samples, channels, rate, settings.Rate );
			rate = settings.Rate;
		}

		if ( settings.Normalize ) Loudness.Normalize( samples, channels, rate );

		if ( settings.Compress && rate != MixerRate )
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

		// An MP3 holds one or two channels: more stay PCM
		if ( !settings.Compress || channels > 2 ) return OpenSoundFile.WriteWav( ToShorts( samples ), info );

		var (left, right) = Split( samples, channels );
		var mp3 = Lame.Encode( left, right, rate, settings.Bitrate, out var encoderDelay );
		info.Delay = encoderDelay + DecoderDelay;

		return OpenSoundFile.WriteMp3( mp3, info );
	}

	/// <summary>
	/// The rate the engine mixes at, which every compressed sound is compiled to.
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
		if ( settings.TrimSilence || settings.Normalize || settings.Gain != 0 || settings.ForceMono ) return true;

		return settings.Rate > 0 && settings.Rate < rate;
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
	/// The loop region in output sample frames: the settings' (seconds, from the start after trimming), else a WAV's own
	/// (its cue chunk's), else none.
	/// </summary>
	static void SetLoop( OpenSoundInfo info, SoundCompileSettings settings, SoundData data, int sourceRate )
	{
		if ( settings.Loop )
		{
			var last = Math.Max( info.Samples - 1, 0 );
			info.LoopStart = Math.Clamp( (int)MathF.Round( settings.Start * info.Rate ), 0, last );
			info.LoopEnd = settings.End > 0 ? Math.Clamp( (int)MathF.Round( settings.End * info.Rate ), 0, last ) : 0;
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

	/// <summary>
	/// 16-bit samples, scaled as <see cref="ToFloats"/> reads them, so 16-bit PCM comes back as it was.
	/// </summary>
	static short[] ToShorts( float[] samples )
	{
		var shorts = new short[samples.Length];
		for ( var i = 0; i < samples.Length; i++ )
		{
			shorts[i] = (short)Math.Clamp( MathF.Round( samples[i] * 32768 ), -32768, 32767 );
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

	/// <summary>
	/// The samples from the first frame above the threshold to the last, with the padding. All of them if none is.
	/// </summary>
	static float[] Trim( float[] samples, int channels, int rate, SoundCompileSettings settings )
	{
		var threshold = MathF.Pow( 10, settings.TrimThreshold / 20 );
		var frames = samples.Length / channels;
		var first = -1;
		var last = -1;

		for ( var frame = 0; frame < frames; frame++ )
		{
			for ( var c = 0; c < channels; c++ )
			{
				if ( MathF.Abs( samples[frame * channels + c] ) <= threshold ) continue;

				if ( first < 0 ) first = frame;
				last = frame;
				break;
			}
		}

		if ( first < 0 ) return samples;

		var pad = (int)MathF.Round( settings.TrimPadMs / 1000 * rate );
		first = Math.Max( first - pad, 0 );
		last = Math.Min( last + pad, frames - 1 );

		return samples.AsSpan( first * channels, (last - first + 1) * channels ).ToArray();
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
