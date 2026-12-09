namespace Sandbox;

/// <summary>
/// The texel formats a <see cref="Ktx2Texture"/> holds, by their Vulkan format number, which is what KTX 2.0 stores.
/// </summary>
internal enum Ktx2Format : uint
{
	Rgba8 = 37,
	Rgba8Srgb = 43,
	Bc1 = 131,
	Bc1Srgb = 132,
	Bc3 = 137,
	Bc3Srgb = 138,
	Bc4 = 139,
	Bc5 = 141,
	Bc7 = 145,
	Bc7Srgb = 146,
}

internal static class Ktx2FormatExtensions
{
	public static bool IsKnown( this Ktx2Format format ) => Enum.IsDefined( format );

	public static bool IsSrgb( this Ktx2Format format )
	{
		return format is Ktx2Format.Rgba8Srgb or Ktx2Format.Bc1Srgb or Ktx2Format.Bc3Srgb or Ktx2Format.Bc7Srgb;
	}

	public static bool IsBlockCompressed( this Ktx2Format format ) => format is not (Ktx2Format.Rgba8 or Ktx2Format.Rgba8Srgb);

	/// <summary>
	/// Bytes in one 4x4 block, or in one texel for an uncompressed format.
	/// </summary>
	public static int BlockBytes( this Ktx2Format format )
	{
		if ( !format.IsBlockCompressed() ) return 4;
		if ( format is Ktx2Format.Bc1 or Ktx2Format.Bc1Srgb or Ktx2Format.Bc4 ) return 8;

		return 16;
	}

	/// <summary>
	/// Texels a block covers across and down: 4 for a block-compressed format, else 1.
	/// </summary>
	public static int BlockSize( this Ktx2Format format ) => format.IsBlockCompressed() ? 4 : 1;

	/// <summary>
	/// Bytes of one mip level of a texture this size.
	/// </summary>
	public static long MipBytes( this Ktx2Format format, int width, int height, int mip )
	{
		var size = format.BlockSize();
		long across = (Math.Max( width >> mip, 1 ) + size - 1) / size;
		long down = (Math.Max( height >> mip, 1 ) + size - 1) / size;

		return across * down * format.BlockBytes();
	}

	/// <summary>
	/// The engine's format for the same texels. sRGB isn't the texture's in the engine: a shader input reads it so or not.
	/// </summary>
	public static ImageFormat ToImageFormat( this Ktx2Format format ) => format switch
	{
		Ktx2Format.Rgba8 or Ktx2Format.Rgba8Srgb => ImageFormat.RGBA8888,
		Ktx2Format.Bc1 or Ktx2Format.Bc1Srgb => ImageFormat.DXT1,
		Ktx2Format.Bc3 or Ktx2Format.Bc3Srgb => ImageFormat.DXT5,
		Ktx2Format.Bc4 => ImageFormat.ATI1N,
		Ktx2Format.Bc5 => ImageFormat.ATI2N,
		Ktx2Format.Bc7 or Ktx2Format.Bc7Srgb => ImageFormat.BC7,
		_ => throw new NotSupportedException( $"KTX2 format {format}" ),
	};
}
