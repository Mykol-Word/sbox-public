namespace Sandbox;

/// <summary>
/// TGA images (Truevision's open format) to RGBA8 rows, top row first: true-colour (15, 16, 24 or 32 bits), colour-mapped
/// and greyscale, run length encoded or not, stored from either corner.
/// </summary>
internal static class TgaDecoder
{
	/// <summary>
	/// The most pixels an image may have.
	/// </summary>
	public const int MaxPixels = 8192 * 8192;

	/// <summary>
	/// The image's texels, or null if it isn't one this reads or the file is cut short.
	/// </summary>
	public static byte[] Decode( ReadOnlySpan<byte> data, out int width, out int height )
	{
		width = 0;
		height = 0;
		if ( data.Length < 18 ) return null;

		int idLength = data[0];
		int mapType = data[1];
		int imageType = data[2];
		int mapFirst = data[3] | data[4] << 8;
		int mapLength = data[5] | data[6] << 8;
		int mapEntryBits = data[7];
		int pixelBits = data[16];
		int descriptor = data[17];

		if ( imageType is not (1 or 2 or 3 or 9 or 10 or 11) ) return null;

		width = data[12] | data[13] << 8;
		height = data[14] | data[15] << 8;
		if ( width == 0 || height == 0 || (long)width * height > MaxPixels ) return null;

		var mapped = imageType is 1 or 9;
		var grey = imageType is 3 or 11;
		var alphaBits = descriptor & 0x0F;
		var at = 18 + idLength;

		// The colour map comes before the pixels whether they use it or not
		byte[] palette = null;
		if ( mapType == 1 )
		{
			var entryBytes = (mapEntryBits + 7) / 8;
			if ( at + mapLength * entryBytes > data.Length ) return null;

			palette = new byte[mapLength * 4];
			for ( var i = 0; i < mapLength; i++ )
			{
				ReadColor( data.Slice( at + i * entryBytes, entryBytes ), mapEntryBits, alphaBits, palette.AsSpan( i * 4, 4 ) );
			}

			at += mapLength * entryBytes;
		}

		if ( mapped && palette is null ) return null;
		if ( at > data.Length ) return null;

		var pixelBytes = (pixelBits + 7) / 8;
		if ( pixelBytes is < 1 or > 4 ) return null;

		var count = width * height;
		var stored = imageType >= 9 ? Unpack( data[at..], count, pixelBytes ) : Raw( data[at..], count * pixelBytes );
		if ( stored is null ) return null;

		var rgba = new byte[count * 4];
		var topFirst = (descriptor & 0x20) != 0;
		var rightFirst = (descriptor & 0x10) != 0;

		for ( var i = 0; i < count; i++ )
		{
			var x = i % width;
			var y = i / width;
			if ( rightFirst ) x = width - 1 - x;
			if ( !topFirst ) y = height - 1 - y;

			var pixel = stored.AsSpan( i * pixelBytes, pixelBytes );
			var texel = rgba.AsSpan( (y * width + x) * 4, 4 );

			if ( mapped ) Lookup( pixel, mapFirst, palette, texel );
			else if ( grey ) Grey( pixel, texel );
			else ReadColor( pixel, pixelBits, alphaBits, texel );
		}

		return rgba;
	}

	/// <summary>
	/// A true-colour value as RGBA: 15 or 16 bits (5 a channel, then an alpha bit if the image has one), 24 (BGR) or 32
	/// (BGRA).
	/// </summary>
	static void ReadColor( ReadOnlySpan<byte> value, int bits, int alphaBits, Span<byte> texel )
	{
		if ( bits is 15 or 16 )
		{
			var packed = value[0] | value[1] << 8;
			texel[0] = Expand5( packed >> 10 );
			texel[1] = Expand5( packed >> 5 );
			texel[2] = Expand5( packed );
			texel[3] = bits == 16 && alphaBits > 0 && (packed & 0x8000) == 0 ? (byte)0 : (byte)255;
			return;
		}

		texel[0] = value[2];
		texel[1] = value[1];
		texel[2] = value[0];
		texel[3] = bits == 32 ? value[3] : (byte)255;
	}

	static void Lookup( ReadOnlySpan<byte> pixel, int mapFirst, byte[] palette, Span<byte> texel )
	{
		var index = (pixel.Length == 1 ? pixel[0] : pixel[0] | pixel[1] << 8) - mapFirst;
		if ( index < 0 || index * 4 >= palette.Length ) return;

		palette.AsSpan( index * 4, 4 ).CopyTo( texel );
	}

	/// <summary>
	/// A grey value, with its alpha after it in a 16-bit image.
	/// </summary>
	static void Grey( ReadOnlySpan<byte> pixel, Span<byte> texel )
	{
		texel[0] = pixel[0];
		texel[1] = pixel[0];
		texel[2] = pixel[0];
		texel[3] = pixel.Length > 1 ? pixel[1] : (byte)255;
	}

	static byte Expand5( int value ) => (byte)((value & 31) * 255 / 31);

	static byte[] Raw( ReadOnlySpan<byte> data, int length )
	{
		if ( length > data.Length ) return null;

		return data[..length].ToArray();
	}

	/// <summary>
	/// Run length encoded pixels as they'd be stored raw: each packet a run of one value, or a stretch of values as they
	/// are, its count in the low seven bits of its header plus one.
	/// </summary>
	static byte[] Unpack( ReadOnlySpan<byte> data, int count, int pixelBytes )
	{
		var stored = new byte[count * pixelBytes];
		var at = 0;
		var pixel = 0;

		while ( pixel < count )
		{
			if ( at >= data.Length ) return null;

			int header = data[at++];
			var packetPixels = (header & 0x7F) + 1;
			var kept = Math.Min( packetPixels, count - pixel );

			if ( (header & 0x80) != 0 )
			{
				if ( at + pixelBytes > data.Length ) return null;

				var value = data.Slice( at, pixelBytes );
				for ( var i = 0; i < kept; i++ )
				{
					value.CopyTo( stored.AsSpan( (pixel + i) * pixelBytes ) );
				}

				at += pixelBytes;
			}
			else
			{
				if ( at + packetPixels * pixelBytes > data.Length ) return null;

				data.Slice( at, kept * pixelBytes ).CopyTo( stored.AsSpan( pixel * pixelBytes ) );
				at += packetPixels * pixelBytes;
			}

			pixel += kept;
		}

		return stored;
	}
}
