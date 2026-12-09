using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// What a texture's texels are, which picks its format and how its mips are made.
/// </summary>
internal enum TextureKind
{
	/// <summary>
	/// sRGB colour and alpha: BC7, mips averaged in linear light.
	/// </summary>
	Color,

	/// <summary>
	/// A tangent-space normal map: BC5 (X and Y), mips averaged and made unit length again.
	/// </summary>
	Normal,

	/// <summary>
	/// One channel of data, in red: BC4, mips averaged as stored.
	/// </summary>
	Mask,
}

/// <summary>
/// Images to compressed textures with every mip, encoded by <see cref="BlockEncoders"/>.
/// </summary>
internal static class TextureEncoder
{
	public static Ktx2Format FormatOf( TextureKind kind ) => kind switch
	{
		TextureKind.Normal => Ktx2Format.Bc5,
		TextureKind.Mask => Ktx2Format.Bc4,
		_ => Ktx2Format.Bc7Srgb,
	};

	/// <summary>
	/// RGBA8 texels, straight alpha, as a texture of the kind's format with mips down to 1x1.
	/// </summary>
	public static Ktx2Texture Encode( Color32[] texels, int width, int height, TextureKind kind ) => Encode( texels, width, height, kind, FormatOf( kind ) );

	/// <summary>
	/// As <see cref="Encode(Color32[], int, int, TextureKind)"/>, in another format.
	/// </summary>
	public static Ktx2Texture Encode( Color32[] texels, int width, int height, TextureKind kind, Ktx2Format format )
	{
		return Encode( Mips( texels, width, height, kind ), width, height, format, kind == TextureKind.Color );
	}

	/// <summary>
	/// The texels and each mip made from them, down to 1x1.
	/// </summary>
	public static List<Color32[]> Mips( Color32[] texels, int width, int height, TextureKind kind )
	{
		var mips = new List<Color32[]> { texels };

		while ( width > 1 || height > 1 )
		{
			mips.Add( Halve( mips[^1], width, height, kind ) );
			width = Math.Max( width / 2, 1 );
			height = Math.Max( height / 2, 1 );
		}

		return mips;
	}

	/// <summary>
	/// A mip chain, the first <paramref name="width"/> by <paramref name="height"/>, in a format: blocks, or for RGBA8 the
	/// texels as they are. Perceptual weighs BC7's error for colour seen in sRGB.
	/// </summary>
	public static Ktx2Texture Encode( List<Color32[]> mips, int width, int height, Ktx2Format format, bool perceptual )
	{
		var texture = new Ktx2Texture { Format = format, Width = width, Height = height };

		for ( var mip = 0; mip < mips.Count; mip++ )
		{
			var texels = MemoryMarshal.AsBytes( mips[mip].AsSpan() );
			var mipWidth = Math.Max( width >> mip, 1 );
			var mipHeight = Math.Max( height >> mip, 1 );

			if ( format.IsBlockCompressed() ) texture.Mips.Add( BlockEncoders.Encode( format, texels, mipWidth, mipHeight, perceptual ) );
			else texture.Mips.Add( texels.ToArray() );
		}

		return texture;
	}

	/// <summary>
	/// The next mip: each texel the average of the two by two it covers (an odd last row or column is left out).
	/// </summary>
	public static Color32[] Halve( Color32[] texels, int width, int height, TextureKind kind )
	{
		var halfWidth = Math.Max( width / 2, 1 );
		var halfHeight = Math.Max( height / 2, 1 );
		var half = new Color32[halfWidth * halfHeight];

		Parallel.For( 0, halfHeight, y =>
		{
			var top = Math.Min( y * 2, height - 1 ) * width;
			var bottom = Math.Min( y * 2 + 1, height - 1 ) * width;

			for ( var x = 0; x < halfWidth; x++ )
			{
				var left = Math.Min( x * 2, width - 1 );
				var right = Math.Min( x * 2 + 1, width - 1 );

				half[y * halfWidth + x] = Average( texels[top + left], texels[top + right], texels[bottom + left], texels[bottom + right], kind );
			}
		} );

		return half;
	}

	static Color32 Average( Color32 a, Color32 b, Color32 c, Color32 d, TextureKind kind )
	{
		var alpha = (byte)((a.a + b.a + c.a + d.a + 2) / 4);

		if ( kind == TextureKind.Color )
		{
			var r = ToSrgb( (ToLinear[a.r] + ToLinear[b.r] + ToLinear[c.r] + ToLinear[d.r]) / 4 );
			var g = ToSrgb( (ToLinear[a.g] + ToLinear[b.g] + ToLinear[c.g] + ToLinear[d.g]) / 4 );
			var bl = ToSrgb( (ToLinear[a.b] + ToLinear[b.b] + ToLinear[c.b] + ToLinear[d.b]) / 4 );
			return new Color32( r, g, bl, alpha );
		}

		if ( kind == TextureKind.Normal )
		{
			var sum = Unpack( a ) + Unpack( b ) + Unpack( c ) + Unpack( d );
			var normal = sum.Length > 0 ? sum.Normal : Vector3.Up;
			return new Color32( Pack( normal.x ), Pack( normal.y ), Pack( normal.z ), alpha );
		}

		return new Color32( (byte)((a.r + b.r + c.r + d.r + 2) / 4), (byte)((a.g + b.g + c.g + d.g + 2) / 4), (byte)((a.b + b.b + c.b + d.b + 2) / 4), alpha );
	}

	/// <summary>
	/// Each sRGB byte's linear value.
	/// </summary>
	static readonly float[] ToLinear = MakeLinear();

	static float[] MakeLinear()
	{
		var linear = new float[256];
		for ( var i = 0; i < 256; i++ )
		{
			var srgb = i / 255f;
			linear[i] = srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow( (srgb + 0.055f) / 1.055f, 2.4f );
		}

		return linear;
	}

	static byte ToSrgb( float linear )
	{
		var srgb = linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow( linear, 1 / 2.4f ) - 0.055f;
		return (byte)Math.Clamp( MathF.Round( srgb * 255 ), 0, 255 );
	}

	static Vector3 Unpack( Color32 texel ) => new( texel.r / 127.5f - 1, texel.g / 127.5f - 1, texel.b / 127.5f - 1 );

	static byte Pack( float value ) => (byte)Math.Clamp( MathF.Round( (value + 1) * 127.5f ), 0, 255 );
}
