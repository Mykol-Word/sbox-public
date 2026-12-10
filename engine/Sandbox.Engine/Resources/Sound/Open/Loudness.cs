namespace Sandbox;

/// <summary>
/// A sound's loudness by ITU-R BS.1770 (K-weighted, gated over 400 ms blocks), and normalizing to a loudness as native's
/// sound compile does.
/// </summary>
internal static class Loudness
{
	/// <summary>
	/// The loudness sounds are normalized to, in LUFS.
	/// </summary>
	public const double Target = -16;

	/// <summary>
	/// Scales interleaved samples to <see cref="Target"/>, then limits their peaks to -1 dBFS. Silence is left as it is.
	/// </summary>
	public static void Normalize( float[] samples, int channels, int rate )
	{
		var loudness = Measure( samples, channels, rate );
		if ( double.IsNegativeInfinity( loudness ) ) return;

		var scale = (float)Math.Pow( 10, (Target - loudness) / 20 );
		for ( var i = 0; i < samples.Length; i++ )
		{
			samples[i] *= scale;
		}

		Limit( samples, channels, rate );
	}

	/// <summary>
	/// The integrated loudness in LUFS: every channel weighs the same. A sound shorter than a block, or with every block
	/// below the absolute gate, is measured as native does: its loudest channel, ungated.
	/// </summary>
	public static double Measure( float[] samples, int channels, int rate )
	{
		var frames = samples.Length / channels;
		var hop = (rate + 5) / 10;
		var segments = frames / hop;

		// Each channel's K-weighted energy in each 100 ms, and in all
		var energy = new double[segments];
		var totals = new double[channels];
		for ( var c = 0; c < channels; c++ )
		{
			var filter = new KWeighting( rate );
			for ( var frame = 0; frame < frames; frame++ )
			{
				var y = filter.Next( samples[frame * channels + c] );
				var squared = y * y;

				totals[c] += squared;
				if ( frame / hop < segments ) energy[frame / hop] += squared;
			}
		}

		// 400 ms blocks every 100 ms, those above -70 LUFS, then those within 10 LU of what's left
		var blocks = new List<double>();
		var absolute = Energy( -70 );
		for ( var start = 0; start + 4 <= segments; start++ )
		{
			var block = (energy[start] + energy[start + 1] + energy[start + 2] + energy[start + 3]) / (4.0 * hop);
			if ( block >= absolute ) blocks.Add( block );
		}

		if ( blocks.Count == 0 )
		{
			var loudest = 0.0;
			foreach ( var total in totals )
			{
				loudest = Math.Max( loudest, total / Math.Max( frames, 1 ) );
			}

			return Lufs( loudest );
		}

		var relative = blocks.Average() * 0.1;
		var sum = 0.0;
		var count = 0;
		foreach ( var block in blocks )
		{
			if ( block < relative ) continue;

			sum += block;
			count++;
		}

		return Lufs( sum / count );
	}

	static double Lufs( double energy ) => energy > 0 ? -0.691 + 10 * Math.Log10( energy ) : double.NegativeInfinity;

	static double Energy( double lufs ) => Math.Pow( 10, (lufs + 0.691) / 10 );

	/// <summary>
	/// Holds peaks to -1 dBFS in place: the gain falls 5 ms ahead of a peak, with a 0.1 ms attack and a 300 ms release
	/// (10% to 90%) in decibels, and the channels linked.
	/// </summary>
	static void Limit( float[] samples, int channels, int rate )
	{
		const double Threshold = -1;

		var frames = samples.Length / channels;
		var ahead = (int)Math.Round( rate * 0.005 );
		var attack = 1 - Math.Exp( -2.2 / (rate * 0.0001) );
		var release = Math.Exp( -2.2 / (rate * 0.3) );
		var limit = Math.Pow( 10, Threshold / 20 );
		var reduction = 0.0;

		for ( var frame = 0; frame < frames; frame++ )
		{
			var peak = 0.0;
			var seen = frame + ahead;
			for ( var c = 0; seen < frames && c < channels; c++ )
			{
				peak = Math.Max( peak, Math.Abs( samples[seen * channels + c] ) );
			}

			var target = peak > limit ? 20 * Math.Log10( peak ) - Threshold : 0;
			reduction = target > reduction ? reduction + attack * (target - reduction) : target + (reduction - target) * release;
			if ( reduction <= 0 ) continue;

			var gain = (float)Math.Pow( 10, -reduction / 20 );
			for ( var c = 0; c < channels; c++ )
			{
				samples[frame * channels + c] *= gain;
			}
		}
	}

	/// <summary>
	/// BS.1770's K-weighting: a high shelf, then a high-pass, designed for the rate (libebur128's analog prototypes).
	/// </summary>
	struct KWeighting
	{
		readonly double b0, b1, b2, a1, a2, a3, a4;
		double s1, s2, t1, t2;

		public KWeighting( int rate )
		{
			// The shelf
			var k = Math.Tan( Math.PI * 1681.974450955533 / rate );
			var q = 0.7071752369554196;
			var vh = Math.Pow( 10, 3.999843853973347 / 20 );
			var vb = Math.Pow( vh, 0.4996667741545416 );
			var a0 = 1 + k / q + k * k;
			b0 = (vh + vb * k / q + k * k) / a0;
			b1 = 2 * (k * k - vh) / a0;
			b2 = (vh - vb * k / q + k * k) / a0;
			a1 = 2 * (k * k - 1) / a0;
			a2 = (1 - k / q + k * k) / a0;

			// The high-pass: 1, -2, 1 over these
			k = Math.Tan( Math.PI * 38.13547087602444 / rate );
			q = 0.5003270373238773;
			a0 = 1 + k / q + k * k;
			a3 = 2 * (k * k - 1) / a0;
			a4 = (1 - k / q + k * k) / a0;
		}

		/// <summary>
		/// The next sample filtered (two biquads, transposed direct form II).
		/// </summary>
		public double Next( double x )
		{
			var shelf = b0 * x + s1;
			s1 = b1 * x - a1 * shelf + s2;
			s2 = b2 * x - a2 * shelf;

			var y = shelf + t1;
			t1 = -2 * shelf - a3 * y + t2;
			t2 = shelf - a4 * y;

			return y;
		}
	}
}
