using SkiaSharp;

namespace Sandbox.TextureLoader;

internal static class Image
{
	internal static readonly HashSet<string> Extensions = new( System.StringComparer.OrdinalIgnoreCase )
	{
		".png",
		".jpg",
		".jpeg",
		".gif",
		".webp",
		".tga",
		".exr",
		".pfm",
		".ies",
	};

	internal static bool IsAppropriate( string url )
	{
		var split = url.Split( '?' )[0];
		var extension = System.IO.Path.GetExtension( split );

		return Extensions.Contains( extension );
	}

	public static Texture Load( System.IO.Stream stream, string debugName )
	{
		System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();

		using var data = SKData.Create( stream );
		SKCodec codec = null;
		try
		{
			codec = SKCodec.Create( data );

			if ( codec == null )
			{
				Log.Warning( $"Error loading image: {debugName}" );
				return default;
			}

			var frameCount = codec.FrameCount;
			if ( frameCount > 1 )
			{
				var animation = new Texture.Animation( codec );
				codec = null; // ownership transferred to Animation

				var texture = CreateTexture( animation.Bitmap );
				texture.IsAnimated = true;
				animation.Texture = new System.WeakReference<Texture>( texture );
				Texture.Animations.Add( animation );

				return texture;
			}
			else
			{
				// Decode straight from the codec asking for straight (unpremultiplied) alpha, the same as
				// Bitmap.Loading does. Going via SKImage.FromEncodedData / SKBitmap.FromImage silently
				// gives premultiplied pixels, which nothing downstream expects.
				var info = new SKImageInfo( codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul );
				using var bitmap = SKBitmap.Decode( codec, info );

				if ( bitmap is null )
				{
					Log.Warning( $"Error decoding image: {debugName}" );
					return default;
				}

				var texture = CreateTexture( bitmap );
				return texture;
			}
		}
		finally
		{
			codec?.Dispose();
		}
	}

	private static Texture CreateTexture( SKBitmap bitmap )
	{
		var format = bitmap.ColorType switch
		{
			SKColorType.Rgba8888 => ImageFormat.RGBA8888,
			SKColorType.Bgra8888 => ImageFormat.BGRA8888,
			SKColorType.Gray8 => ImageFormat.I8,
			_ => throw new System.Exception( $"bitmap.ColorType is {bitmap.ColorType} - unsupported" ),
		};

		int numMips = (int)Math.Log2( Math.Min( bitmap.Width, bitmap.Height ) ) + 1;

		var texture = Texture.Create( bitmap.Width, bitmap.Height, format )
			.WithData( bitmap.GetPixels(), bitmap.ByteCount )
			.WithMips( numMips )
			.Finish();

		return texture;
	}

	public static Texture Load( BaseFileSystem filesystem, string filename, bool warnOnMissing = true )
	{
		filename = filename.Normalize();

		try
		{
			Texture tex = default;

			var extension = System.IO.Path.GetExtension( filename );
			if ( extension is ".exr" or ".pfm" )
			{
				using var bitmap = Bitmap.CreateFromHdrBytes( filesystem.ReadAllBytes( filename ), extension );
				return bitmap?.ToTexture();
			}

			if ( extension == ".tga" )
			{
				using var tgaBitmap = Bitmap.CreateFromTgaBytes( filesystem.ReadAllBytes( filename ).ToArray() );
				tex = tgaBitmap?.ToTexture();
			}
			else if ( extension == ".ies" )
			{
				var bytes = filesystem.ReadAllBytes( filename ).ToArray();
				using var iesBitmap = Bitmap.CreateFromIesBytes( bytes );

				if ( iesBitmap is not null )
					return iesBitmap.ToTexture();
			}
			else
			{
				using var stream = filesystem.OpenRead( filename );
				tex = Load( stream, filename );
			}

			return tex;
		}
		catch ( System.IO.FileNotFoundException e )
		{
			if ( warnOnMissing )
			{
				Log.Warning( $"Image.Load: {filename} not found ({e.Message})" );
			}
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Image.Load: {filename}: {e.Message}" );
		}

		return null;
	}
}
