namespace Sandbox;

/// <summary>
/// How a material's alpha is used: not at all, cut out at a threshold, or blended.
/// </summary>
internal enum PbrAlphaMode
{
	Opaque,
	Mask,
	Blend,
}

/// <summary>
/// An image a material uses: the name its compressed texture is named after (its path, or its owner's and index), and
/// how to read its encoded bytes when they're needed.
/// </summary>
internal sealed record PbrImage( string Name, Func<byte[]> Read );

/// <summary>
/// A material as glTF's metallic-roughness model describes one
/// (https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html#materials): images and their factors, colours linear.
/// </summary>
internal sealed class PbrMaterial
{
	/// <summary>
	/// What the textures made for this material alone are named after: a .pbrmat's path, or a glTF's and the index.
	/// </summary>
	public string Name { get; init; }

	public PbrImage BaseColor { get; init; }
	public Color BaseColorFactor { get; init; } = Color.White;

	/// <summary>
	/// Roughness in green, metalness in blue.
	/// </summary>
	public PbrImage MetallicRoughness { get; init; }
	public float MetallicFactor { get; init; } = 1;
	public float RoughnessFactor { get; init; } = 1;

	/// <summary>
	/// A tangent-space normal map, green pointing up the texture (glTF's).
	/// </summary>
	public PbrImage Normal { get; init; }
	public float NormalScale { get; init; } = 1;

	/// <summary>
	/// Occlusion in red.
	/// </summary>
	public PbrImage Occlusion { get; init; }
	public float OcclusionStrength { get; init; } = 1;

	public PbrImage Emissive { get; init; }
	public Color EmissiveFactor { get; init; } = Color.Black;

	/// <summary>
	/// KHR_materials_emissive_strength: the emission's multiplier past 1.
	/// </summary>
	public float EmissiveStrength { get; init; } = 1;

	public PbrAlphaMode AlphaMode { get; init; }
	public float AlphaCutoff { get; init; } = 0.5f;
	public bool DoubleSided { get; init; }
}
