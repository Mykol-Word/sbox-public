using System.Text.Json;

namespace Sandbox;

/// <summary>
/// The JSON part of a glTF 2.0 asset, as much of it as a model needs
/// (https://registry.khronos.org/glTF/specs/2.0/glTF-2.0.html). Indices refer into the lists.
/// </summary>
internal sealed class GltfDocument
{
	public GltfAsset Asset { get; set; }

	/// <summary>
	/// The scene to show, or null for the first.
	/// </summary>
	public int? Scene { get; set; }

	public List<GltfScene> Scenes { get; set; } = [];
	public List<GltfNode> Nodes { get; set; } = [];
	public List<GltfMesh> Meshes { get; set; } = [];
	public List<GltfSkin> Skins { get; set; } = [];
	public List<GltfAnimation> Animations { get; set; } = [];
	public List<GltfAccessor> Accessors { get; set; } = [];
	public List<GltfBufferView> BufferViews { get; set; } = [];
	public List<GltfBuffer> Buffers { get; set; } = [];
	public List<GltfMaterial> Materials { get; set; } = [];
	public List<GltfTexture> Textures { get; set; } = [];
	public List<GltfImage> Images { get; set; } = [];

	/// <summary>
	/// Extensions a reader must understand to read the asset at all.
	/// </summary>
	public List<string> ExtensionsRequired { get; set; } = [];
}

internal sealed class GltfAsset
{
	public string Version { get; set; }
}

internal sealed class GltfScene
{
	public string Name { get; set; }
	public List<int> Nodes { get; set; } = [];
}

/// <summary>
/// A node's transform is a column-major <see cref="Matrix"/>, or translation, rotation (a quaternion, x y z w) and scale.
/// </summary>
internal sealed class GltfNode
{
	public string Name { get; set; }
	public int? Mesh { get; set; }

	/// <summary>
	/// The skin that moves its mesh's vertices, if they're skinned.
	/// </summary>
	public int? Skin { get; set; }

	public List<int> Children { get; set; } = [];
	public float[] Matrix { get; set; }
	public float[] Translation { get; set; }
	public float[] Rotation { get; set; }
	public float[] Scale { get; set; }
}

/// <summary>
/// The joints (nodes) that move skinned vertices, and for each an inverse bind matrix (an accessor of column-major MAT4s,
/// identity when there's none): from the model's space into the joint's at the bind pose.
/// </summary>
internal sealed class GltfSkin
{
	public string Name { get; set; }
	public List<int> Joints { get; set; } = [];
	public int? InverseBindMatrices { get; set; }
}

/// <summary>
/// Keyframes for nodes: each channel moves one node's translation, rotation or scale by a sampler's keys.
/// </summary>
internal sealed class GltfAnimation
{
	public string Name { get; set; }
	public List<GltfChannel> Channels { get; set; } = [];
	public List<GltfAnimationSampler> Samplers { get; set; } = [];
}

internal sealed class GltfChannel
{
	public int Sampler { get; set; }
	public GltfChannelTarget Target { get; set; }
}

internal sealed class GltfChannelTarget
{
	public int? Node { get; set; }

	/// <summary>
	/// translation, rotation, scale or weights (morph targets).
	/// </summary>
	public string Path { get; set; }
}

/// <summary>
/// Key times in seconds (<see cref="Input"/>) and values (<see cref="Output"/>), and how to go between keys: LINEAR,
/// STEP, or CUBICSPLINE, where each key is an in tangent, a value and an out tangent.
/// </summary>
internal sealed class GltfAnimationSampler
{
	public int Input { get; set; }
	public int Output { get; set; }
	public string Interpolation { get; set; } = "LINEAR";
}

internal sealed class GltfMesh
{
	public string Name { get; set; }
	public List<GltfPrimitive> Primitives { get; set; } = [];
}

internal sealed class GltfPrimitive
{
	/// <summary>
	/// Accessors by attribute: POSITION, NORMAL, TANGENT, TEXCOORD_0, COLOR_0...
	/// </summary>
	public Dictionary<string, int> Attributes { get; set; } = [];

	public int? Indices { get; set; }
	public int? Material { get; set; }

	/// <summary>
	/// What its vertices draw; 4 is triangles.
	/// </summary>
	public int Mode { get; set; } = GltfPrimitiveMode.Triangles;
}

internal static class GltfPrimitiveMode
{
	public const int Triangles = 4;
}

/// <summary>
/// A typed view of a buffer: <see cref="Count"/> elements of <see cref="Type"/> (SCALAR, VEC2, VEC3, VEC4, MAT4), each
/// component a <see cref="ComponentType"/>.
/// </summary>
internal sealed class GltfAccessor
{
	/// <summary>
	/// Null for an accessor of zeros.
	/// </summary>
	public int? BufferView { get; set; }

	public int ByteOffset { get; set; }
	public int ComponentType { get; set; }

	/// <summary>
	/// Integer components stand for 0..1, or -1..1 when signed.
	/// </summary>
	public bool Normalized { get; set; }

	public int Count { get; set; }
	public string Type { get; set; }

	/// <summary>
	/// Values that replace some of the elements; not supported.
	/// </summary>
	public JsonElement? Sparse { get; set; }
}

internal static class GltfComponentType
{
	public const int Byte = 5120;
	public const int UnsignedByte = 5121;
	public const int Short = 5122;
	public const int UnsignedShort = 5123;
	public const int UnsignedInt = 5125;
	public const int Float = 5126;
}

internal sealed class GltfBufferView
{
	public int Buffer { get; set; }
	public int ByteOffset { get; set; }
	public int ByteLength { get; set; }

	/// <summary>
	/// Bytes from one element to the next, or null when they're packed.
	/// </summary>
	public int? ByteStride { get; set; }
}

/// <summary>
/// A buffer's bytes are in a file (<see cref="Uri"/> relative to the .gltf), a data URI, or, with no uri, a .glb's
/// binary chunk.
/// </summary>
internal sealed class GltfBuffer
{
	public string Uri { get; set; }
	public int ByteLength { get; set; }
}

internal sealed class GltfMaterial
{
	public string Name { get; set; }
	public GltfPbrMetallicRoughness PbrMetallicRoughness { get; set; }
	public GltfTextureInfo NormalTexture { get; set; }
	public GltfTextureInfo OcclusionTexture { get; set; }
	public GltfTextureInfo EmissiveTexture { get; set; }

	/// <summary>
	/// Linear RGB.
	/// </summary>
	public float[] EmissiveFactor { get; set; }

	/// <summary>
	/// OPAQUE, MASK or BLEND.
	/// </summary>
	public string AlphaMode { get; set; } = "OPAQUE";

	public float AlphaCutoff { get; set; } = 0.5f;
	public bool DoubleSided { get; set; }
	public GltfMaterialExtensions Extensions { get; set; }
}

internal sealed class GltfMaterialExtensions
{
	[System.Text.Json.Serialization.JsonPropertyName( "KHR_materials_emissive_strength" )]
	public GltfEmissiveStrength EmissiveStrength { get; set; }
}

internal sealed class GltfEmissiveStrength
{
	public float EmissiveStrength { get; set; } = 1;
}

internal sealed class GltfPbrMetallicRoughness
{
	/// <summary>
	/// Linear RGBA.
	/// </summary>
	public float[] BaseColorFactor { get; set; }

	public GltfTextureInfo BaseColorTexture { get; set; }
	public float MetallicFactor { get; set; } = 1;
	public float RoughnessFactor { get; set; } = 1;

	/// <summary>
	/// Roughness in green, metalness in blue.
	/// </summary>
	public GltfTextureInfo MetallicRoughnessTexture { get; set; }
}

/// <summary>
/// A texture a material uses. Scale is a normal texture's (its X and Y), strength an occlusion texture's.
/// </summary>
internal sealed class GltfTextureInfo
{
	public int Index { get; set; }
	public float Scale { get; set; } = 1;
	public float Strength { get; set; } = 1;
}

internal sealed class GltfTexture
{
	public int? Source { get; set; }
}

/// <summary>
/// An image's bytes are in a file or data URI (<see cref="Uri"/>), or a buffer view.
/// </summary>
internal sealed class GltfImage
{
	public string Uri { get; set; }
	public int? BufferView { get; set; }
	public string MimeType { get; set; }
}
