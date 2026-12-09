using Matrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;

namespace Sandbox;

internal static partial class GltfModels
{
	/// <summary>
	/// glTF keys can fall at any time; an animation's frames are evenly spaced, at this rate.
	/// </summary>
	const float FrameRate = 30;

	/// <summary>
	/// A sampler's keys: their times, their values (<see cref="Components"/> each), and how to go between them.
	/// </summary>
	internal sealed record Channel( float[] Times, float[] Values, int Components, string Interpolation );

	/// <summary>
	/// What an animation moves on one node.
	/// </summary>
	sealed class NodeChannels
	{
		public Channel Translation;
		public Channel Rotation;
		public Channel Scale;
	}

	/// <summary>
	/// Each animation as frames of the skeleton's bones, each bone relative to its parent (as the builder takes a frame).
	/// Joints move with their ancestors too, joints or not. Left out: morph weights, and nodes that are no joint's.
	/// </summary>
	static void AddAnimations( ModelBuilder builder, GltfFile file, Skeleton skeleton )
	{
		var document = file.Document;
		var parentOfNode = ParentOfNode( document );

		for ( var index = 0; index < document.Animations.Count; index++ )
		{
			var animation = document.Animations[index];
			var channels = ReadChannels( file, animation, out var duration );
			if ( channels.Count == 0 ) continue;

			var built = builder.AddAnimation( animation.Name ?? $"animation_{index}", FrameRate );
			var frames = (int)MathF.Ceiling( duration * FrameRate ) + 1;

			for ( var frame = 0; frame < frames; frame++ )
			{
				var time = MathF.Min( frame / FrameRate, duration );
				built.AddFrame( BonePoses( document, skeleton, parentOfNode, channels, time ) );
			}
		}
	}

	/// <summary>
	/// Every bone at a time, in the order they were added: a root in the model's space, the rest in their parent's.
	/// </summary>
	static List<Transform> BonePoses( GltfDocument document, Skeleton skeleton, Dictionary<int, int> parentOfNode, Dictionary<int, NodeChannels> channels, float time )
	{
		var joints = skeleton.Skin.Joints;
		var world = new Transform[joints.Count];

		for ( var joint = 0; joint < joints.Count; joint++ )
		{
			world[joint] = ToGame( WorldAt( document, joints[joint], parentOfNode, channels, time ) );
		}

		var poses = new List<Transform>( joints.Count );

		foreach ( var joint in skeleton.JointOfBone )
		{
			var parent = skeleton.ParentOfJoint[joint];
			poses.Add( parent < 0 ? world[joint] : world[parent].ToLocal( world[joint] ) );
		}

		return poses;
	}

	/// <summary>
	/// A node's transform into the model's space at a time: its own, then each ancestor's.
	/// </summary>
	static Matrix4x4 WorldAt( GltfDocument document, int node, Dictionary<int, int> parentOfNode, Dictionary<int, NodeChannels> channels, float time )
	{
		var world = LocalAt( document.Nodes[node], channels.GetValueOrDefault( node ), time );

		// At most one step per node, so a malformed file's loop ends
		for ( var step = 0; step < document.Nodes.Count; step++ )
		{
			if ( !parentOfNode.TryGetValue( node, out node ) ) break;

			world *= LocalAt( document.Nodes[node], channels.GetValueOrDefault( node ), time );
		}

		return world;
	}

	/// <summary>
	/// A node's transform at a time: its own, with what the animation moves on it in place.
	/// </summary>
	static Matrix4x4 LocalAt( GltfNode node, NodeChannels moved, float time )
	{
		if ( moved is null ) return LocalMatrix( node );

		var (scale, rotation, translation) = RestPose( node );
		if ( moved.Scale is { } s ) scale = ToVector( Sample( s, time ) );
		if ( moved.Rotation is { } r ) rotation = NumericsQuaternion.Normalize( ToQuaternion( Sample( r, time ) ) );
		if ( moved.Translation is { } t ) translation = ToVector( Sample( t, time ) );

		return Matrix4x4.CreateScale( scale ) * Matrix4x4.CreateFromQuaternion( rotation ) * Matrix4x4.CreateTranslation( translation );
	}

	/// <summary>
	/// A node's own scale, rotation and translation, from its matrix if it has one.
	/// </summary>
	static (NumericsVector3 Scale, NumericsQuaternion Rotation, NumericsVector3 Translation) RestPose( GltfNode node )
	{
		if ( node.Matrix is { Length: 16 } )
		{
			Matrix4x4.Decompose( LocalMatrix( node ), out var matrixScale, out var matrixRotation, out var matrixTranslation );
			return (matrixScale, matrixRotation, matrixTranslation);
		}

		var scale = node.Scale is { Length: 3 } s ? new NumericsVector3( s[0], s[1], s[2] ) : NumericsVector3.One;
		var rotation = node.Rotation is { Length: 4 } r ? new NumericsQuaternion( r[0], r[1], r[2], r[3] ) : NumericsQuaternion.Identity;
		var translation = node.Translation is { Length: 3 } t ? new NumericsVector3( t[0], t[1], t[2] ) : NumericsVector3.Zero;

		return (scale, rotation, translation);
	}

	static NumericsVector3 ToVector( float[] v ) => new( v[0], v[1], v[2] );
	static NumericsQuaternion ToQuaternion( float[] v ) => new( v[0], v[1], v[2], v[3] );

	/// <summary>
	/// What an animation moves, by node, and how long it is: its last key's time.
	/// </summary>
	static Dictionary<int, NodeChannels> ReadChannels( GltfFile file, GltfAnimation animation, out float duration )
	{
		var channels = new Dictionary<int, NodeChannels>();
		duration = 0;

		foreach ( var channel in animation.Channels )
		{
			if ( channel.Target?.Node is not { } node ) continue;

			var path = channel.Target.Path;
			if ( path is not ("translation" or "rotation" or "scale") ) continue;

			var sampler = animation.Samplers[channel.Sampler];
			var times = file.ReadFloats( sampler.Input, out _ );
			if ( times.Length == 0 ) continue;

			var values = file.ReadFloats( sampler.Output, out var components );
			var read = new Channel( times, values, components, sampler.Interpolation );
			duration = MathF.Max( duration, times[^1] );

			if ( !channels.TryGetValue( node, out var moved ) )
			{
				moved = new NodeChannels();
				channels[node] = moved;
			}

			if ( path == "translation" ) moved.Translation = read;
			else if ( path == "rotation" ) moved.Rotation = read;
			else moved.Scale = read;
		}

		return channels;
	}

	/// <summary>
	/// A channel's value at a time, held at its first and last keys outside them. Rotations (four components) go between
	/// keys along the shortest arc.
	/// </summary>
	internal static float[] Sample( Channel channel, float time )
	{
		var times = channel.Times;
		var last = times.Length - 1;

		if ( time <= times[0] ) return Value( channel, 0 );
		if ( time >= times[last] ) return Value( channel, last );

		var next = Array.BinarySearch( times, time );
		if ( next >= 0 ) return Value( channel, next );

		next = ~next;
		var key = next - 1;
		var span = times[next] - times[key];
		var s = (time - times[key]) / span;

		if ( channel.Interpolation == "STEP" ) return Value( channel, key );
		if ( channel.Interpolation == "CUBICSPLINE" ) return Hermite( channel, key, next, s, span );

		var from = Value( channel, key );
		var to = Value( channel, next );

		if ( channel.Components == 4 )
		{
			var rotation = NumericsQuaternion.Slerp( ToQuaternion( from ), ToQuaternion( to ), s );
			return [rotation.X, rotation.Y, rotation.Z, rotation.W];
		}

		var value = new float[channel.Components];
		for ( var c = 0; c < value.Length; c++ )
		{
			value[c] = from[c] + (to[c] - from[c]) * s;
		}

		return value;
	}

	/// <summary>
	/// A key's value. A cubic spline key is an in tangent, the value, then an out tangent.
	/// </summary>
	static float[] Value( Channel channel, int key )
	{
		var n = channel.Components;
		var at = channel.Interpolation == "CUBICSPLINE" ? (key * 3 + 1) * n : key * n;

		return channel.Values.AsSpan( at, n ).ToArray();
	}

	/// <summary>
	/// The cubic Hermite spline between two keys, from the first's value and out tangent to the second's in tangent and
	/// value, the tangents scaled by the time between them (glTF's CUBICSPLINE).
	/// </summary>
	static float[] Hermite( Channel channel, int key, int next, float s, float span )
	{
		var n = channel.Components;
		var values = channel.Values;
		var s2 = s * s;
		var s3 = s2 * s;

		var value = new float[n];
		for ( var c = 0; c < n; c++ )
		{
			var from = values[(key * 3 + 1) * n + c];
			var outTangent = values[(key * 3 + 2) * n + c];
			var inTangent = values[next * 3 * n + c];
			var to = values[(next * 3 + 1) * n + c];

			value[c] = (2 * s3 - 3 * s2 + 1) * from + (s3 - 2 * s2 + s) * span * outTangent + (-2 * s3 + 3 * s2) * to + (s3 - s2) * span * inTangent;
		}

		return value;
	}
}
