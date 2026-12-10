using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// The LAME MP3 encoder the engine ships (libmp3lame, LGPL), called directly: variable bitrate up to a most, the sample
/// rate kept.
/// </summary>
internal static unsafe partial class Lame
{
	[LibraryImport( "libmp3lame", EntryPoint = "lame_init" )]
	private static partial IntPtr Init();

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_in_samplerate" )]
	private static partial int SetInputRate( IntPtr encoder, int rate );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_out_samplerate" )]
	private static partial int SetOutputRate( IntPtr encoder, int rate );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_num_channels" )]
	private static partial int SetChannels( IntPtr encoder, int channels );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_mode" )]
	private static partial int SetMode( IntPtr encoder, int mode );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_VBR" )]
	private static partial int SetVbr( IntPtr encoder, int mode );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_VBR_q" )]
	private static partial int SetVbrQuality( IntPtr encoder, int quality );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_VBR_max_bitrate_kbps" )]
	private static partial int SetMaxBitrate( IntPtr encoder, int kbps );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_quality" )]
	private static partial int SetQuality( IntPtr encoder, int quality );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_set_bWriteVbrTag" )]
	private static partial int SetWriteTag( IntPtr encoder, int write );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_init_params" )]
	private static partial int InitParams( IntPtr encoder );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_get_encoder_delay" )]
	private static partial int GetEncoderDelay( IntPtr encoder );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_encode_buffer" )]
	private static partial int EncodeBuffer( IntPtr encoder, short* left, short* right, int samples, byte* mp3, int size );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_encode_flush" )]
	private static partial int Flush( IntPtr encoder, byte* mp3, int size );

	[LibraryImport( "libmp3lame", EntryPoint = "lame_close" )]
	private static partial int Close( IntPtr encoder );

	const int JointStereo = 1;
	const int Mono = 3;

	/// <summary>
	/// LAME's default variable bitrate mode.
	/// </summary>
	const int VbrMtrh = 4;

	/// <summary>
	/// Variable bitrate at its best quality, held under the bitrate setting: about native's size (its compiled sounds
	/// average under their setting too), closer to the source.
	/// </summary>
	const int VbrQuality = 0;

	/// <summary>
	/// LAME's "high quality" setting (0 best, 9 fastest).
	/// </summary>
	const int Quality = 2;

	/// <summary>
	/// One or two channels of 16-bit samples as an MP3 of at most a bitrate, without a tag frame. <paramref name="delay"/>
	/// is the encoder's: the samples of silence it puts first.
	/// </summary>
	public static byte[] Encode( short[] left, short[] right, int rate, int kbps, out int delay )
	{
		var encoder = Init();
		if ( encoder == IntPtr.Zero ) throw new InvalidOperationException( "LAME didn't start" );

		try
		{
			SetInputRate( encoder, rate );
			SetOutputRate( encoder, rate );
			SetChannels( encoder, right is null ? 1 : 2 );
			SetMode( encoder, right is null ? Mono : JointStereo );
			SetVbr( encoder, VbrMtrh );
			SetVbrQuality( encoder, VbrQuality );
			SetMaxBitrate( encoder, kbps );
			SetQuality( encoder, Quality );
			SetWriteTag( encoder, 0 );

			if ( InitParams( encoder ) < 0 ) throw new NotSupportedException( $"LAME won't encode {rate} Hz at {kbps} kbps" );

			delay = GetEncoderDelay( encoder );

			// LAME's own bound for its output: 1.25 times the samples plus 7200 bytes, and a flush of up to 7200
			var mp3 = new byte[left.Length * 5 / 4 + 7200 * 2];
			var written = 0;

			fixed ( short* l = left )
			fixed ( short* r = right )
			fixed ( byte* output = mp3 )
			{
				// LAME reads only the left channel of a mono sound
				var second = right is null ? l : r;
				var encoded = EncodeBuffer( encoder, l, second, left.Length, output, mp3.Length );
				if ( encoded < 0 ) throw new InvalidOperationException( $"LAME failed to encode ({encoded})" );
				written += encoded;

				var flushed = Flush( encoder, output + written, mp3.Length - written );
				if ( flushed < 0 ) throw new InvalidOperationException( $"LAME failed to finish ({flushed})" );
				written += flushed;
			}

			return mp3.AsSpan( 0, written ).ToArray();
		}
		finally
		{
			Close( encoder );
		}
	}
}
