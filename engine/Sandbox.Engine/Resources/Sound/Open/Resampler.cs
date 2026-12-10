namespace Sandbox;

/// <summary>
/// Sample rate conversion: each output sample a windowed-sinc (Lanczos) sum of the input around it, filtered below the
/// lower rate's Nyquist frequency so going down doesn't alias.
/// </summary>
internal static class Resampler
{
	/// <summary>
	/// The sinc's lobes on each side: the filter's sharpness.
	/// </summary>
	const int Lobes = 16;

	/// <summary>
	/// Interleaved samples at another rate, the same length in time.
	/// </summary>
	public static float[] Resample( float[] samples, int channels, int from, int to )
	{
		var frames = samples.Length / channels;
		// Rounded up, as native's lengths are
		var outFrames = (int)(((long)frames * to + from - 1) / from);
		var output = new float[outFrames * channels];

		var step = (double)from / to;
		var cutoff = Math.Min( 1.0, (double)to / from );
		var radius = Lobes / cutoff;

		Parallel.For( 0, outFrames, frame =>
		{
			var center = frame * step;
			var first = Math.Max( (int)Math.Floor( center - radius ) + 1, 0 );
			var last = Math.Min( (int)Math.Floor( center + radius ), frames - 1 );

			for ( var c = 0; c < channels; c++ )
			{
				double sum = 0, weights = 0;

				for ( var i = first; i <= last; i++ )
				{
					var x = (i - center) * cutoff;
					var weight = Sinc( x ) * Sinc( x / Lobes );
					sum += samples[i * channels + c] * weight;
					weights += weight;
				}

				output[frame * channels + c] = weights == 0 ? 0 : (float)(sum / weights);
			}
		} );

		return output;
	}

	static double Sinc( double x )
	{
		if ( Math.Abs( x ) < 1e-9 ) return 1;

		var px = Math.PI * x;
		return Math.Sin( px ) / px;
	}
}
