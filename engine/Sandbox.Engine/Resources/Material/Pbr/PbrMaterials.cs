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
		Apply( material, fileSystem, pbr );
		return material;
	}

	/// <summary>
	/// Sets everything a description says on a material <see cref="Create"/> made, features off as well as on, so the
	/// same material can take a changed description.
	/// </summary>
	public static void Apply( Material material, BaseFileSystem fileSystem, PbrMaterial pbr )
	{
		// The shader's tint is sRGB
		material.Set( "g_tColor", Load( fileSystem, PbrTextures.Color( pbr ) ) ?? Texture.White );
		material.Set( "g_vColorTint", pbr.BaseColorFactor.ToSrgb() );

		material.Set( "g_tNormal", Load( fileSystem, PbrTextures.NormalRoughness( pbr ) ) ?? PbrTextures.FlatNormal( pbr ) );
		material.Set( "g_flRoughnessScaleFactor", 1f );
		material.Set( "g_tAmbientOcclusion", Load( fileSystem, PbrTextures.Occlusion( pbr ) ) ?? Texture.White );

		SetMetalness( material, fileSystem, pbr );
		SetAlpha( material, pbr );
		SetEmission( material, fileSystem, pbr );

		material.SetFeature( "F_RENDER_BACKFACES", pbr.DoubleSided ? 1 : 0 );
	}

	static Texture Load( BaseFileSystem fileSystem, OpenTexture texture ) => texture is null ? null : OpenTextures.Load( fileSystem, texture );

	public static PbrAlphaMode AlphaModeOf( string mode ) => mode switch
	{
		"MASK" => PbrAlphaMode.Mask,
		"BLEND" => PbrAlphaMode.Blend,
		_ => PbrAlphaMode.Opaque,
	};

	static void SetMetalness( Material material, BaseFileSystem fileSystem, PbrMaterial pbr )
	{
		var inColor = PbrTextures.MetalnessInColor( pbr );
		var onItsOwn = PbrTextures.MetalnessOnItsOwn( pbr );

		material.SetFeature( "F_METALNESS_TEXTURE", inColor || onItsOwn ? 1 : 0 );
		material.Set( "g_flMetalness", pbr.MetallicFactor );

		if ( onItsOwn ) material.Set( "g_tMetalness", Load( fileSystem, PbrTextures.Metalness( pbr ) ) ?? Texture.White );
	}

	static void SetAlpha( Material material, PbrMaterial pbr )
	{
		var factor = pbr.BaseColorFactor.a;

		// The shader tests the texture's alpha alone: the factor's goes into the threshold
		material.SetFeature( "F_ALPHA_TEST", pbr.AlphaMode == PbrAlphaMode.Mask ? 1 : 0 );
		material.Set( "g_flAlphaTestReference", Math.Clamp( pbr.AlphaCutoff / MathF.Max( factor, 0.0001f ), 0.01f, 0.99f ) );

		material.SetFeature( "F_TRANSLUCENT", pbr.AlphaMode == PbrAlphaMode.Blend ? 1 : 0 );
		material.Set( "g_flOpacityScale", factor );
	}

	/// <summary>
	/// The emission: the image (or white) times the factor and strength. The shader takes that as a tint up to 1 (sRGB)
	/// and a power of two past it.
	/// </summary>
	static void SetEmission( Material material, BaseFileSystem fileSystem, PbrMaterial pbr )
	{
		var factor = pbr.EmissiveFactor * pbr.EmissiveStrength;
		var brightest = MathF.Max( factor.r, MathF.Max( factor.g, factor.b ) );
		var emits = pbr.Emissive is not null || brightest > 0;

		material.SetFeature( "F_SELF_ILLUM", emits ? 1 : 0 );
		if ( !emits ) return;

		var tint = factor;
		var brightness = 0f;
		if ( brightest > 1 )
		{
			tint = factor * (1 / brightest);
			brightness = MathF.Log2( brightest );
		}

		material.Set( "g_tSelfIllumMask", Load( fileSystem, PbrTextures.Emissive( pbr ) ) ?? Texture.White );
		material.Set( "g_vSelfIllumTint", tint.WithAlpha( 1 ).ToSrgb() );
		material.Set( "g_flSelfIllumBrightness", brightness );
		material.Set( "g_flSelfIllumScale", 1f );
		material.Set( "g_flSelfIllumAlbedoFactor", 0f );
	}
}
