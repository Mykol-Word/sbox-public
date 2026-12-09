namespace Sandbox;

/// <summary>
/// <see cref="PbrMaterial"/>s as the engine's materials: a copy of the default material (the standard shader, complex
/// packing), its textures from <see cref="PbrTextures"/>, its factors and features set.
/// </summary>
internal static class PbrMaterials
{
	const string DefaultMaterial = "materials/default.vmat";

	public static Material Create( BaseFileSystem fileSystem, PbrMaterial pbr )
	{
		var material = Material.Load( DefaultMaterial ).CreateCopy( pbr.Name );

		// The shader's tint is sRGB
		material.Set( "g_tColor", PbrTextures.Color( fileSystem, pbr ) ?? Texture.White );
		material.Set( "g_vColorTint", pbr.BaseColorFactor.ToSrgb() );

		material.Set( "g_tNormal", PbrTextures.NormalRoughness( fileSystem, pbr ) );
		material.Set( "g_flRoughnessScaleFactor", 1f );
		material.Set( "g_tAmbientOcclusion", PbrTextures.Occlusion( fileSystem, pbr ) ?? Texture.White );

		SetMetalness( material, fileSystem, pbr );
		SetAlpha( material, pbr );
		SetEmission( material, fileSystem, pbr );

		if ( pbr.DoubleSided ) material.SetFeature( "F_RENDER_BACKFACES", 1 );

		return material;
	}

	static void SetMetalness( Material material, BaseFileSystem fileSystem, PbrMaterial pbr )
	{
		if ( PbrTextures.MetalnessInColor( pbr ) )
		{
			material.SetFeature( "F_METALNESS_TEXTURE", 1 );
			return;
		}

		if ( PbrTextures.MetalnessOnItsOwn( pbr ) )
		{
			material.SetFeature( "F_METALNESS_TEXTURE", 1 );
			material.Set( "g_tMetalness", PbrTextures.Metalness( fileSystem, pbr ) );
			return;
		}

		material.Set( "g_flMetalness", pbr.MetallicFactor );
	}

	static void SetAlpha( Material material, PbrMaterial pbr )
	{
		var factor = pbr.BaseColorFactor.a;

		if ( pbr.AlphaMode == PbrAlphaMode.Mask )
		{
			// The shader tests the texture's alpha alone: the factor's goes into the threshold
			material.SetFeature( "F_ALPHA_TEST", 1 );
			material.Set( "g_flAlphaTestReference", Math.Clamp( pbr.AlphaCutoff / MathF.Max( factor, 0.0001f ), 0.01f, 0.99f ) );
			return;
		}

		if ( pbr.AlphaMode == PbrAlphaMode.Blend )
		{
			material.SetFeature( "F_TRANSLUCENT", 1 );
			material.Set( "g_flOpacityScale", factor );
		}
	}

	/// <summary>
	/// The emission: the image (or white) times the factor and strength. The shader takes that as a tint up to 1 (sRGB)
	/// and a power of two past it.
	/// </summary>
	static void SetEmission( Material material, BaseFileSystem fileSystem, PbrMaterial pbr )
	{
		var factor = pbr.EmissiveFactor * pbr.EmissiveStrength;
		var brightest = MathF.Max( factor.r, MathF.Max( factor.g, factor.b ) );
		if ( pbr.Emissive is null && brightest <= 0 ) return;

		var tint = factor;
		var brightness = 0f;
		if ( brightest > 1 )
		{
			tint = factor * (1 / brightest);
			brightness = MathF.Log2( brightest );
		}

		material.SetFeature( "F_SELF_ILLUM", 1 );
		material.Set( "g_tSelfIllumMask", PbrTextures.Emissive( fileSystem, pbr ) ?? Texture.White );
		material.Set( "g_vSelfIllumTint", tint.WithAlpha( 1 ).ToSrgb() );
		material.Set( "g_flSelfIllumBrightness", brightness );
		material.Set( "g_flSelfIllumScale", 1f );
		material.Set( "g_flSelfIllumAlbedoFactor", 0f );
	}
}
