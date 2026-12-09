using SkiaSharp;
using System.Runtime.InteropServices;

namespace Sandbox;

public partial class Bitmap
{
	/// <summary>
	/// Decodes a bitmap from TGA file data (<see cref="TgaDecoder"/>).
	/// </summary>
	public static Bitmap CreateFromTgaBytes( byte[] data )
	{
		if ( !IsTga( data ) )
			return default;

		var texels = TgaDecoder.Decode( data, out var width, out var height );
		if ( texels is null )
			return null;

		var bitmap = new SKBitmap( width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul );
		Marshal.Copy( texels, 0, bitmap.GetPixels(), texels.Length );

		return new Bitmap( bitmap );
	}

	/// <summary>
	/// Return true if this data is a Tga file
	/// </summary>
	public static bool IsTga( byte[] data )
	{
		if ( data is null || data.Length < 18 ) return false;
		int imageType = data[2];

		// Colour-mapped, true-colour and greyscale, each raw or run length encoded
		if ( imageType is 1 or 2 or 3 or 9 or 10 or 11 )
		{
			int width = data[12] | (data[13] << 8);
			int height = data[14] | (data[15] << 8);
			return width > 0 && height > 0;
		}

		return false;
	}
}
