using System;

namespace Resources;

[TestClass]
public class SoundTests
{
	/// <summary>
	/// A compiled sound's info travels in the file: a WAV's "sbox" chunk, an MP3's ID3 TXXX frame (the audio after it).
	/// </summary>
	[TestMethod]
	public void InfoRoundTrip()
	{
		var info = new OpenSoundInfo { Source = "1:abc", Channels = 2, Rate = 22050, Samples = 3, Delay = 1105, LoopStart = 1, LoopEnd = 0 };

		var wav = OpenSoundFile.WriteWav( [1, 2, 3, 4, 5, 6], info );
		var fromWav = OpenSoundFile.Read( wav, out var wavIsMp3, out _ );
		Assert.IsFalse( wavIsMp3 );
		Assert.AreEqual( "1:abc", fromWav.Source );
		Assert.AreEqual( 3, fromWav.Samples );
		Assert.AreEqual( 1, fromWav.LoopStart );
		CollectionAssert.AreEqual( new short[] { 1, 2, 3, 4, 5, 6 }, Shorts( SoundData.FromWav( wav ).PCMData ) );

		byte[] audio = [0xFF, 0xFB, 0x90, 0x00];
		var mp3 = OpenSoundFile.WriteMp3( audio, info );
		var fromMp3 = OpenSoundFile.Read( mp3, out var isMp3, out var audioStart );
		Assert.IsTrue( isMp3 );
		Assert.AreEqual( 1105, fromMp3.Delay );
		CollectionAssert.AreEqual( audio, mp3.AsSpan( audioStart ).ToArray() );
	}

	/// <summary>
	/// Resampling keeps the length in time and a tone's pitch: a 1 kHz tone at 44.1 kHz taken to 22.05 kHz crosses zero
	/// as often.
	/// </summary>
	[TestMethod]
	public void ResamplingKeepsLengthAndPitch()
	{
		var tone = new float[44100];
		for ( var i = 0; i < tone.Length; i++ )
		{
			tone[i] = MathF.Sin( 2 * MathF.PI * 1000 * i / 44100f );
		}

		var half = Resampler.Resample( tone, 1, 44100, 22050 );
		Assert.AreEqual( 22050, half.Length );

		var crossings = 0;
		for ( var i = 1; i < half.Length; i++ )
		{
			if ( half[i - 1] < 0 && half[i] >= 0 ) crossings++;
		}

		Assert.AreEqual( 1000, crossings, 2 );
	}

	/// <summary>
	/// Loudness as native's normalize measured these (its log): a stereo tone at 0.1 is -19.99 LUFS at 1 kHz and -21.83 at
	/// 100 Hz (the K-weighting); a second of it then a second 40 dB down is gated to -20.70; shorter than a block (400 ms),
	/// it's measured ungated, by its loudest channel.
	/// </summary>
	[TestMethod]
	public void LoudnessMatchesNative()
	{
		Assert.AreEqual( -19.99, Loudness.Measure( Tone( 2, 1000, _ => 0.1f ), 2, 48000 ), 0.02 );
		Assert.AreEqual( -21.83, Loudness.Measure( Tone( 2, 100, _ => 0.1f ), 2, 48000 ), 0.05 );
		Assert.AreEqual( -20.70, Loudness.Measure( Tone( 2, 1000, t => t < 1 ? 0.1f : 0.001f ), 2, 48000 ), 0.02 );
		Assert.AreEqual( -23.01, Loudness.Measure( Tone( 0.3, 1000, _ => 0.1f ), 2, 48000 ), 0.02 );
	}

	/// <summary>
	/// A stereo tone at 48 kHz, both channels the same.
	/// </summary>
	static float[] Tone( double seconds, double hz, Func<double, float> amplitude )
	{
		var frames = (int)(seconds * 48000);
		var samples = new float[frames * 2];
		for ( var i = 0; i < frames; i++ )
		{
			var t = i / 48000.0;
			var x = amplitude( t ) * (float)Math.Sin( 2 * Math.PI * hz * t );
			samples[i * 2] = x;
			samples[i * 2 + 1] = x;
		}

		return samples;
	}

	static short[] Shorts( byte[] pcm )
	{
		var shorts = new short[pcm.Length / 2];
		Buffer.BlockCopy( pcm, 0, shorts, 0, pcm.Length );
		return shorts;
	}
}
