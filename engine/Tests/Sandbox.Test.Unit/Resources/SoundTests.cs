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

	static short[] Shorts( byte[] pcm )
	{
		var shorts = new short[pcm.Length / 2];
		Buffer.BlockCopy( pcm, 0, shorts, 0, pcm.Length );
		return shorts;
	}
}
