using System.Globalization;

namespace Sandbox;

/// <summary>
/// A <see cref="PbrMaterial"/>'s textures in the standard shader's layout (complex packing), packed from its images, as
/// <see cref="OpenTexture"/>s to load or make ahead. Factors the shader has no multiplier for are baked in.
/// </summary>
internal static class PbrTextures
{
	/// <summary>
	/// A flat tangent-space normal: straight out of the surface.
	/// </summary>
	static readonly Color32 Flat = new( 128, 128, 255, 255 );

	/// <summary>
	/// Metalness goes in the colour texture's alpha for an opaque material with a metallic-roughness image: the shader
	/// reads it there unless alpha is opacity.
	/// </summary>
	public static bool MetalnessInColor( PbrMaterial material ) => material.AlphaMode == PbrAlphaMode.Opaque && material.MetallicRoughness is not null;

	/// <summary>
	/// Metalness gets a texture of its own for a cut out or blended material with a metallic-roughness image.
	/// </summary>
	public static bool MetalnessOnItsOwn( PbrMaterial material ) => material.AlphaMode != PbrAlphaMode.Opaque && material.MetallicRoughness is not null;

	/// <summary>
	/// The compressed textures a material's images make, by path, made yet or not: what ships with it.
	/// </summary>
	public static List<string> CompiledPaths( PbrMaterial material )
	{
		var paths = new List<string>();

		if ( MetalnessInColor( material ) ) paths.Add( $"{material.Name}.color.ktx2" );
		else if ( material.BaseColor is not null ) paths.Add( OpenTextures.CompiledPath( material.BaseColor.Name, TextureKind.Color ) );

		if ( material.Normal is not null || material.MetallicRoughness is not null ) paths.Add( $"{material.Name}.normal.ktx2" );
		if ( material.Occlusion is not null ) paths.Add( $"{material.Name}.occlusion.ktx2" );
		if ( material.Emissive is not null ) paths.Add( OpenTextures.CompiledPath( material.Emissive.Name, TextureKind.Color ) );
		if ( MetalnessOnItsOwn( material ) ) paths.Add( $"{material.Name}.metalness.ktx2" );

		return paths;
	}

	/// <summary>
	/// Albedo in RGB; alpha the image's (opacity), or metalness (<see cref="MetalnessInColor"/>). Null with no image for it.
	/// </summary>
	public static OpenTexture Color( PbrMaterial material )
	{
		if ( !MetalnessInColor( material ) )
		{
			if ( Read( material.BaseColor ) is not { } bytes ) return null;

			return OpenTextures.OfImage( material.BaseColor.Name, bytes, TextureKind.Color );
		}

		var color = Read( material.BaseColor );
		var metallicRoughness = Read( material.MetallicRoughness );
		var metallic = material.MetallicFactor;
		var source = Source( color, metallicRoughness, metallic );

		return new OpenTexture( $"{material.Name}.color.ktx2", source, compress => PackColor( color, metallicRoughness, metallic, compress ) );
	}

	/// <summary>
	/// The normal, hemi-octahedral in RG, and roughness in B, from the normal map and the metallic-roughness image (flat,
	/// and the roughness factor, where there's none). Null with neither: <see cref="FlatNormal"/> stands in.
	/// </summary>
	public static OpenTexture NormalRoughness( PbrMaterial material )
	{
		var normal = Read( material.Normal );
		var metallicRoughness = Read( material.MetallicRoughness );
		if ( normal is null && metallicRoughness is null ) return null;

		var scale = material.NormalScale;
		var roughness = material.RoughnessFactor;
		var source = Source( normal, metallicRoughness, scale, roughness );

		return new OpenTexture( $"{material.Name}.normal.ktx2", source, compress => PackNormal( normal, metallicRoughness, scale, roughness, compress ) );
	}

	/// <summary>
	/// A small flat normal with the roughness factor, made in memory and not kept, for a material with neither a normal
	/// map nor a metallic-roughness image.
	/// </summary>
	public static Texture FlatNormal( PbrMaterial material )
	{
		return TextureLoader.Ktx2.Create( PackNormal( null, null, 1, material.RoughnessFactor, false ), $"{material.Name}.normal" );
	}

	/// <summary>
	/// Occlusion in R, its strength baked in. Null with no image for it.
	/// </summary>
	public static OpenTexture Occlusion( PbrMaterial material )
	{
		if ( Read( material.Occlusion ) is not { } image ) return null;

		var strength = material.OcclusionStrength;

		return new OpenTexture( $"{material.Name}.occlusion.ktx2", Source( image, strength ), compress => PackOcclusion( image, strength, compress ) );
	}

	/// <summary>
	/// The emission's image as it is (its factor is the shader's tint). Null with no image for it.
	/// </summary>
	public static OpenTexture Emissive( PbrMaterial material )
	{
		if ( Read( material.Emissive ) is not { } bytes ) return null;

		return OpenTextures.OfImage( material.Emissive.Name, bytes, TextureKind.Color );
	}

	/// <summary>
	/// Metalness in every channel (the shader reads G) for <see cref="MetalnessOnItsOwn"/>, else null.
	/// </summary>
	public static OpenTexture Metalness( PbrMaterial material )
	{
		if ( !MetalnessOnItsOwn( material ) ) return null;
		if ( Read( material.MetallicRoughness ) is not { } image ) return null;

		var metallic = material.MetallicFactor;

		return new OpenTexture( $"{material.Name}.metalness.ktx2", Source( image, metallic ), compress => PackMetalness( image, metallic, compress ) );
	}

	/// <summary>
	/// Every texture made from a material's images: what to make ahead of its being drawn.
	/// </summary>
	public static List<OpenTexture> Textures( PbrMaterial material )
	{
		var textures = new List<OpenTexture>();

		foreach ( var texture in new[] { Color( material ), NormalRoughness( material ), Occlusion( material ), Emissive( material ), Metalness( material ) } )
		{
			if ( texture is not null ) textures.Add( texture );
		}

		return textures;
	}

	static Ktx2Texture PackColor( byte[] color, byte[] metallicRoughness, float metallic, bool compress )
	{
		var texels = Texels( out var width, out var height, color, metallicRoughness );
		var packed = texels[0] ?? Filled( width * height, new Color32( 255, 255, 255, 255 ) );

		for ( var i = 0; i < packed.Length; i++ )
		{
			var value = texels[1] is null ? (byte)255 : texels[1][i].b;
			packed[i].a = Scale( value, metallic );
		}

		return TextureEncoder.Encode( packed, width, height, TextureKind.Color, compress ? Ktx2Format.Bc7Srgb : Ktx2Format.Rgba8 );
	}

	/// <summary>
	/// The normals and roughness, packed mip by mip. A mip's normal is the average of the full-size normals under it, not
	/// made unit length until it's packed: the shorter it is, the more they disagree, and the rougher the surface looks
	/// from that far (as native's packing, HemiOctIsoRoughness, makes it: <see cref="Spread"/>).
	/// </summary>
	static Ktx2Texture PackNormal( byte[] normalMap, byte[] metallicRoughness, float scale, float roughnessFactor, bool compress )
	{
		var texels = Texels( out var width, out var height, normalMap, metallicRoughness );
		var normals = new Vector3[width * height];
		var roughness = new float[width * height];

		for ( var i = 0; i < normals.Length; i++ )
		{
			normals[i] = Unpack( texels[0] is null ? Flat : Scaled( texels[0][i], scale ) ).Normal;

			var value = texels[1] is null ? 255 : texels[1][i].g;
			roughness[i] = value / 255f * roughnessFactor;
		}

		var packed = new List<Color32[]>();
		var mipWidth = width;
		var mipHeight = height;

		while ( true )
		{
			packed.Add( PackNormalMip( normals, roughness ) );
			if ( mipWidth == 1 && mipHeight == 1 ) break;

			normals = Halve( normals, mipWidth, mipHeight );
			roughness = Halve( roughness, mipWidth, mipHeight );
			mipWidth = Math.Max( mipWidth / 2, 1 );
			mipHeight = Math.Max( mipHeight / 2, 1 );
		}

		return TextureEncoder.Encode( packed, width, height, compress ? Ktx2Format.Bc7 : Ktx2Format.Rgba8, false );
	}

	static Color32[] PackNormalMip( Vector3[] normals, float[] roughness )
	{
		var texels = new Color32[normals.Length];

		for ( var i = 0; i < texels.Length; i++ )
		{
			var length = normals[i].Length;
			var normal = length > 0 ? normals[i] / length : Vector3.Up;
			var rough = MathF.Sqrt( roughness[i] * roughness[i] + 3 * Spread( length ) );

			var (r, g) = HemiOctahedron( normal );
			texels[i] = new Color32( r, g, ToByte( rough ), 255 );
		}

		return texels;
	}

	/// <summary>
	/// How spread out normals are whose average has this length: 1/kappa of the von Mises-Fisher distribution with it.
	/// Roughness grows by 3 of it, squared; of the forms tried, that's closest to native's packed mips (a mean 0.022 off,
	/// 0.064 for the plain average; probes/iso-roughness.cs).
	/// </summary>
	static float Spread( float length )
	{
		if ( length >= 0.9999f ) return 0;
		if ( length <= 0 ) return float.MaxValue;

		return (1 - length * length) / (3 * length - length * length * length);
	}

	/// <summary>
	/// The next mip of values averaged two by two, as <see cref="TextureEncoder.Halve"/> averages texels.
	/// </summary>
	static Vector3[] Halve( Vector3[] values, int width, int height )
	{
		var halfWidth = Math.Max( width / 2, 1 );
		var halfHeight = Math.Max( height / 2, 1 );
		var half = new Vector3[halfWidth * halfHeight];

		for ( var y = 0; y < halfHeight; y++ )
		{
			var top = Math.Min( y * 2, height - 1 ) * width;
			var bottom = Math.Min( y * 2 + 1, height - 1 ) * width;

			for ( var x = 0; x < halfWidth; x++ )
			{
				var left = Math.Min( x * 2, width - 1 );
				var right = Math.Min( x * 2 + 1, width - 1 );

				half[y * halfWidth + x] = (values[top + left] + values[top + right] + values[bottom + left] + values[bottom + right]) / 4;
			}
		}

		return half;
	}

	static float[] Halve( float[] values, int width, int height )
	{
		var halfWidth = Math.Max( width / 2, 1 );
		var halfHeight = Math.Max( height / 2, 1 );
		var half = new float[halfWidth * halfHeight];

		for ( var y = 0; y < halfHeight; y++ )
		{
			var top = Math.Min( y * 2, height - 1 ) * width;
			var bottom = Math.Min( y * 2 + 1, height - 1 ) * width;

			for ( var x = 0; x < halfWidth; x++ )
			{
				var left = Math.Min( x * 2, width - 1 );
				var right = Math.Min( x * 2 + 1, width - 1 );

				half[y * halfWidth + x] = (values[top + left] + values[top + right] + values[bottom + left] + values[bottom + right]) / 4;
			}
		}

		return half;
	}

	static Ktx2Texture PackOcclusion( byte[] image, float strength, bool compress )
	{
		var texels = Texels( out var width, out var height, image )[0];
		if ( texels is null ) return null;

		for ( var i = 0; i < texels.Length; i++ )
		{
			var value = ToByte( 1 + strength * (texels[i].r / 255f - 1) );
			texels[i] = new Color32( value, value, value, 255 );
		}

		return TextureEncoder.Encode( texels, width, height, TextureKind.Mask, compress ? Ktx2Format.Bc4 : Ktx2Format.Rgba8 );
	}

	static Ktx2Texture PackMetalness( byte[] image, float metallic, bool compress )
	{
		var texels = Texels( out var width, out var height, image )[0];
		if ( texels is null ) return null;

		for ( var i = 0; i < texels.Length; i++ )
		{
			var value = Scale( texels[i].b, metallic );
			texels[i] = new Color32( value, value, value, 255 );
		}

		return TextureEncoder.Encode( texels, width, height, TextureKind.Mask, compress ? Ktx2Format.Bc1 : Ktx2Format.Rgba8 );
	}

	/// <summary>
	/// The standard shader's hemi-octahedral encoding of a tangent-space normal, as it decodes it: r + g - 256/255 and
	/// r - g are the normal's projection onto the octahedron (so 128, 128 is flat). Normals into the surface are taken
	/// as along it.
	/// </summary>
	internal static (byte R, byte G) HemiOctahedron( Vector3 normal )
	{
		var z = MathF.Max( normal.z, 0 );
		var sum = MathF.Abs( normal.x ) + MathF.Abs( normal.y ) + z;
		if ( sum <= 0 ) return (128, 128);

		var x = normal.x / sum;
		var y = normal.y / sum;

		return (ToByte( (x + y + 256f / 255f) / 2 ), ToByte( (x - y + 256f / 255f) / 2 ));
	}

	static Vector3 Unpack( Color32 texel ) => new( texel.r / 127.5f - 1, texel.g / 127.5f - 1, texel.b / 127.5f - 1 );

	static Color32 Pack( Vector3 normal ) => new( ToByte( (normal.x + 1) / 2 ), ToByte( (normal.y + 1) / 2 ), ToByte( (normal.z + 1) / 2 ), 255 );

	/// <summary>
	/// A normal map's texel with its X and Y scaled (glTF's normal scale), made unit length again.
	/// </summary>
	static Color32 Scaled( Color32 texel, float scale )
	{
		if ( scale == 1 ) return texel;

		var normal = Unpack( texel );
		normal = new Vector3( normal.x * scale, normal.y * scale, normal.z );
		return Pack( normal.Normal );
	}

	/// <summary>
	/// The images' texels, each scaled to the largest width and height among them; an image missing or that can't be
	/// decoded stays null. 4 by 4 with none.
	/// </summary>
	static Color32[][] Texels( out int width, out int height, params byte[][] images )
	{
		var bitmaps = new Bitmap[images.Length];
		width = 0;
		height = 0;

		try
		{
			for ( var i = 0; i < images.Length; i++ )
			{
				if ( images[i] is null ) continue;

				bitmaps[i] = Bitmap.CreateFromBytes( images[i] );
				if ( bitmaps[i] is null ) continue;

				width = Math.Max( width, bitmaps[i].Width );
				height = Math.Max( height, bitmaps[i].Height );
			}

			if ( width == 0 || height == 0 ) (width, height) = (4, 4);

			var texels = new Color32[images.Length][];
			for ( var i = 0; i < bitmaps.Length; i++ )
			{
				if ( bitmaps[i] is null ) continue;

				texels[i] = TexelsAt( bitmaps[i], width, height );
			}

			return texels;
		}
		finally
		{
			foreach ( var bitmap in bitmaps )
			{
				bitmap?.Dispose();
			}
		}
	}

	static Color32[] TexelsAt( Bitmap bitmap, int width, int height )
	{
		if ( bitmap.Width == width && bitmap.Height == height ) return bitmap.GetPixels32();

		using var scaled = bitmap.Resize( width, height );
		return scaled.GetPixels32();
	}

	static Color32[] Filled( int count, Color32 texel )
	{
		var texels = new Color32[count];
		Array.Fill( texels, texel );
		return texels;
	}

	/// <summary>
	/// An image's bytes, or null for none, or one that isn't there to read (which is then as if there were none).
	/// </summary>
	static byte[] Read( PbrImage image ) => image?.Read();

	/// <summary>
	/// What a texture is made from, as text: each image's hash ("-" for none) and each factor.
	/// </summary>
	static string Source( params object[] parts )
	{
		var text = new List<string>();

		foreach ( var part in parts )
		{
			if ( part is byte[] bytes ) text.Add( OpenTextures.Hash( bytes ) );
			else if ( part is float value ) text.Add( value.ToString( "R", CultureInfo.InvariantCulture ) );
			else text.Add( "-" );
		}

		return string.Join( ',', text );
	}

	static byte Scale( byte value, float factor ) => ToByte( value / 255f * factor );

	static byte ToByte( float value ) => (byte)Math.Clamp( MathF.Round( value * 255 ), 0, 255 );
}
