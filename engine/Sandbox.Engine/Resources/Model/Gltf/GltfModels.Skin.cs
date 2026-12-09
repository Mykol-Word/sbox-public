using System.IO;
using System.Runtime.InteropServices;
using Matrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace Sandbox;

internal static partial class GltfModels
{
	/// <summary>
	/// A vertex moved by up to four bones: the engine's <see cref="Vertex"/>, less its second texture coordinates, with
	/// the bones and their weights.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct SkinnedVertex
	{
		[VertexLayout.Position] public Vector3 Position;
		[VertexLayout.Color] public Color32 Color;
		[VertexLayout.Normal] public Vector3 Normal;
		[VertexLayout.TexCoord] public Vector4 TexCoord0;
		[VertexLayout.Tangent] public Vector4 Tangent;
		[VertexLayout.BlendIndices] public Color32 BlendIndices;
		[VertexLayout.BlendWeight] public Color32 BlendWeights;
	}

	/// <summary>
	/// The skin the model's skinned meshes share, or null if none is skinned. A model has one skeleton, so meshes with
	/// different skins aren't supported.
	/// </summary>
	static GltfSkin SkinOf( GltfDocument document, List<(GltfNode Node, Matrix4x4 World)> nodes )
	{
		GltfSkin skin = null;

		foreach ( var (node, _) in nodes )
		{
			if ( node.Skin is not { } index ) continue;

			var next = document.Skins[index];
			if ( skin is not null && skin != next )
				throw new NotSupportedException( "glTF meshes with different skins: a model has one skeleton" );

			skin = next;
		}

		return skin;
	}

	/// <summary>
	/// The bones made for a skin: each bone's joint (in the order they were added), each joint's bone, and each joint's
	/// parent joint (-1 for a root).
	/// </summary>
	sealed record Skeleton( GltfSkin Skin, List<int> JointOfBone, int[] BoneOfJoint, int[] ParentOfJoint );

	/// <summary>
	/// A bone for each of the skin's joints, parents before children, at its bind pose. The builder takes a bone's pose
	/// in the model's space, not its parent's (a child's position isn't added to its parent's in the bind pose).
	/// </summary>
	static Skeleton AddBones( ModelBuilder builder, GltfFile file, GltfSkin skin )
	{
		var binds = BindPoses( file, skin );
		var names = BoneNames( file.Document, skin.Joints );
		var parents = JointParents( file.Document, skin.Joints );
		var order = ParentsFirst( parents );

		var boneOfJoint = new int[skin.Joints.Count];

		for ( var bone = 0; bone < order.Count; bone++ )
		{
			var joint = order[bone];
			boneOfJoint[joint] = bone;

			var parent = parents[joint] < 0 ? null : names[parents[joint]];
			builder.AddBone( names[joint], binds[joint].Position, binds[joint].Rotation, parent );
		}

		return new Skeleton( skin, order, boneOfJoint, parents );
	}

	/// <summary>
	/// Each joint's bind pose in the model's space: the inverse of its inverse bind matrix, in the game's axes and units.
	/// </summary>
	static Transform[] BindPoses( GltfFile file, GltfSkin skin )
	{
		var matrices = skin.InverseBindMatrices is { } accessor ? file.ReadFloats( accessor, out _ ) : null;
		var poses = new Transform[skin.Joints.Count];

		for ( var joint = 0; joint < poses.Length; joint++ )
		{
			var inverseBind = matrices is null ? Matrix4x4.Identity : ReadMatrix( matrices, joint );
			if ( !Matrix4x4.Invert( inverseBind, out var bind ) )
				throw new InvalidDataException( $"glTF joint {joint}'s inverse bind matrix has no inverse" );

			if ( !Matrix4x4.Decompose( bind, out var scale, out _, out _ ) || !IsUniform( scale ) )
				throw new NotSupportedException( $"glTF joint {joint}'s bind pose is scaled unevenly" );

			poses[joint] = ToGame( bind );
		}

		return poses;
	}

	/// <summary>
	/// A column-major MAT4 for row vectors, which read in order it is already.
	/// </summary>
	static Matrix4x4 ReadMatrix( float[] values, int element )
	{
		var m = values.AsSpan( element * 16, 16 );
		return new Matrix4x4( m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15] );
	}

	static bool IsUniform( NumericsVector3 scale )
	{
		var tolerance = 1e-3f * MathF.Abs( scale.X );
		return MathF.Abs( scale.X - scale.Y ) < tolerance && MathF.Abs( scale.X - scale.Z ) < tolerance;
	}

	/// <summary>
	/// A node's transform into the model's space in the game's axes and units, without its scale: bones have none. A
	/// uniform scale (an exporter's unit change on the armature) left out keeps every joint where it is.
	/// </summary>
	static Transform ToGame( Matrix4x4 matrix )
	{
		if ( !Matrix4x4.Decompose( matrix, out _, out var rotation, out var translation ) )
			throw new InvalidDataException( "glTF joint transform isn't a scale, rotation and translation" );

		// The axes swap is a rotation, so a quaternion's axis swaps like any vector
		var axis = ToGame( new NumericsVector3( rotation.X, rotation.Y, rotation.Z ) );
		return new Transform( ToGame( translation ) * UnitsPerMetre, new Rotation( axis.x, axis.y, axis.z, rotation.W ) );
	}

	/// <summary>
	/// Each joint's node name, made unique, or a name from its index if it has none.
	/// </summary>
	static string[] BoneNames( GltfDocument document, List<int> joints )
	{
		var names = new string[joints.Count];
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		for ( var joint = 0; joint < joints.Count; joint++ )
		{
			var name = document.Nodes[joints[joint]].Name;
			if ( string.IsNullOrWhiteSpace( name ) || used.Contains( name ) ) name = $"{name ?? "joint"}_{joint}";

			used.Add( name );
			names[joint] = name;
		}

		return names;
	}

	/// <summary>
	/// Each joint's parent: its nearest ancestor that's a joint of the skin, or -1.
	/// </summary>
	static int[] JointParents( GltfDocument document, List<int> joints )
	{
		var parentOfNode = ParentOfNode( document );

		var jointOfNode = new Dictionary<int, int>();
		for ( var joint = 0; joint < joints.Count; joint++ )
		{
			jointOfNode[joints[joint]] = joint;
		}

		var parents = new int[joints.Count];

		for ( var joint = 0; joint < joints.Count; joint++ )
		{
			parents[joint] = -1;

			// At most one step per node, so a malformed file's loop ends
			var node = joints[joint];
			for ( var step = 0; step < document.Nodes.Count; step++ )
			{
				if ( !parentOfNode.TryGetValue( node, out node ) ) break;
				if ( !jointOfNode.TryGetValue( node, out var parent ) ) continue;

				parents[joint] = parent;
				break;
			}
		}

		return parents;
	}

	static Dictionary<int, int> ParentOfNode( GltfDocument document )
	{
		var parentOfNode = new Dictionary<int, int>();

		for ( var node = 0; node < document.Nodes.Count; node++ )
		{
			foreach ( var child in document.Nodes[node].Children )
			{
				parentOfNode[child] = node;
			}
		}

		return parentOfNode;
	}

	/// <summary>
	/// The joints with each one's parent before it, otherwise in the skin's order.
	/// </summary>
	static List<int> ParentsFirst( int[] parents )
	{
		var order = new List<int>();
		var added = new bool[parents.Length];

		for ( var joint = 0; joint < parents.Length; joint++ )
		{
			// The joint and its ancestors not yet added, then added from the top down
			var chain = new Stack<int>();
			for ( var at = joint; at >= 0 && !added[at]; at = parents[at] )
			{
				added[at] = true;
				chain.Push( at );
			}

			while ( chain.TryPop( out var next ) )
			{
				order.Add( next );
			}
		}

		return order;
	}

	/// <summary>
	/// The vertices with the bones that move them, from <c>JOINTS_0</c> and <c>WEIGHTS_0</c>.
	/// </summary>
	static SkinnedVertex[] Skin( GltfFile file, GltfPrimitive primitive, Vertex[] vertices, int[] boneOfJoint )
	{
		var joints = ReadAttribute( file, primitive, "JOINTS_0", out var jointComponents );
		var weights = ReadAttribute( file, primitive, "WEIGHTS_0", out var weightComponents );
		if ( joints is null || weights is null || jointComponents != 4 || weightComponents != 4 )
			throw new InvalidDataException( "glTF skinned primitive needs JOINTS_0 and WEIGHTS_0, four each" );

		var skinned = new SkinnedVertex[vertices.Length];

		for ( var v = 0; v < vertices.Length; v++ )
		{
			skinned[v] = new SkinnedVertex
			{
				Position = vertices[v].Position,
				Color = vertices[v].Color,
				Normal = vertices[v].Normal,
				TexCoord0 = vertices[v].TexCoord0,
				Tangent = vertices[v].Tangent,
				BlendIndices = Bones( joints, v, boneOfJoint ),
				BlendWeights = Weights( weights, v ),
			};
		}

		return skinned;
	}

	static Color32 Bones( float[] joints, int vertex, int[] boneOfJoint )
	{
		Span<byte> bones = stackalloc byte[4];

		for ( var i = 0; i < 4; i++ )
		{
			var bone = boneOfJoint[(int)joints[vertex * 4 + i]];
			if ( bone > byte.MaxValue ) throw new NotSupportedException( "glTF skin with more than 256 joints" );

			bones[i] = (byte)bone;
		}

		return new Color32( bones[0], bones[1], bones[2], bones[3] );
	}

	/// <summary>
	/// Four weights as bytes that add up to 255.
	/// </summary>
	static Color32 Weights( float[] weights, int vertex )
	{
		var at = vertex * 4;
		var sum = weights[at] + weights[at + 1] + weights[at + 2] + weights[at + 3];
		if ( sum <= 0 ) return new Color32( 255, 0, 0, 0 );

		Span<byte> bytes = stackalloc byte[4];
		var total = 0;
		var largest = 0;

		for ( var i = 0; i < 4; i++ )
		{
			bytes[i] = (byte)MathF.Round( weights[at + i] / sum * 255 );
			total += bytes[i];
			if ( weights[at + i] > weights[at + largest] ) largest = i;
		}

		// Rounding can leave the total a little off: the largest weight takes the difference
		bytes[largest] = (byte)(bytes[largest] + 255 - total);

		return new Color32( bytes[0], bytes[1], bytes[2], bytes[3] );
	}
}
