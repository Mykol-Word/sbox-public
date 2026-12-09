using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Resources;

[TestClass]
public class GltfTests
{
	/// <summary>
	/// A .glb: header, JSON chunk, binary chunk, each chunk padded to four bytes.
	/// </summary>
	static byte[] Glb( string json, byte[] binary )
	{
		var jsonBytes = Pad( Encoding.UTF8.GetBytes( json ), (byte)' ' );
		var binaryBytes = Pad( binary, 0 );

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		writer.Write( 0x46546C67u );
		writer.Write( 2u );
		writer.Write( (uint)(12 + 8 + jsonBytes.Length + 8 + binaryBytes.Length) );
		writer.Write( (uint)jsonBytes.Length );
		writer.Write( 0x4E4F534Au );
		writer.Write( jsonBytes );
		writer.Write( (uint)binaryBytes.Length );
		writer.Write( 0x004E4942u );
		writer.Write( binaryBytes );
		return stream.ToArray();
	}

	static byte[] Pad( byte[] bytes, byte with )
	{
		var padded = new byte[(bytes.Length + 3) / 4 * 4];
		Array.Fill( padded, with );
		bytes.CopyTo( padded, 0 );
		return padded;
	}

	static byte[] Floats( params float[] values )
	{
		var bytes = new byte[values.Length * 4];
		for ( var i = 0; i < values.Length; i++ )
			BinaryPrimitives.WriteSingleLittleEndian( bytes.AsSpan( i * 4 ), values[i] );

		return bytes;
	}

	[TestMethod]
	public void BinaryWithInterleavedVertices()
	{
		// Three vertices, each a position then a normal (24 bytes), then three 16-bit indices
		var vertices = Floats( 0, 0, 0, 0, 0, 1, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1 );
		byte[] indices = [0, 0, 2, 0, 1, 0];
		byte[] binary = [.. vertices, .. indices];

		var json = $$"""
			{
				"asset": { "version": "2.0" },
				"buffers": [ { "byteLength": {{binary.Length}} } ],
				"bufferViews": [
					{ "buffer": 0, "byteOffset": 0, "byteLength": 72, "byteStride": 24 },
					{ "buffer": 0, "byteOffset": 72, "byteLength": 6 }
				],
				"accessors": [
					{ "bufferView": 0, "byteOffset": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
					{ "bufferView": 0, "byteOffset": 12, "componentType": 5126, "count": 3, "type": "VEC3" },
					{ "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
				],
				"meshes": [ { "primitives": [ { "attributes": { "POSITION": 0, "NORMAL": 1 }, "indices": 2 } ] } ]
			}
			""";

		var file = GltfFile.Read( Glb( json, binary ), _ => throw new FileNotFoundException() );

		CollectionAssert.AreEqual( new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }, file.ReadFloats( 0, out var components ) );
		Assert.AreEqual( 3, components );
		CollectionAssert.AreEqual( new float[] { 0, 0, 1, 0, 0, 1, 0, 0, 1 }, file.ReadFloats( 1, out _ ) );
		CollectionAssert.AreEqual( new[] { 0, 2, 1 }, file.ReadIntegers( 2 ) );
		Assert.AreEqual( 1, file.Document.Meshes[0].Primitives[0].Attributes["NORMAL"] );
	}

	/// <summary>glTF's up, forward and left (+Y, +Z, +X) are the game's.</summary>
	[TestMethod]
	public void AxesBecomeTheGames()
	{
		Assert.AreEqual( Vector3.Up, GltfModels.ToGame( new System.Numerics.Vector3( 0, 1, 0 ) ) );
		Assert.AreEqual( Vector3.Forward, GltfModels.ToGame( new System.Numerics.Vector3( 0, 0, 1 ) ) );
		Assert.AreEqual( Vector3.Left, GltfModels.ToGame( new System.Numerics.Vector3( 1, 0, 0 ) ) );
	}

	/// <summary>Meshes are taken in the file's order, depth first: draw order and collision follow it.</summary>
	[TestMethod]
	public void NodesInFileOrder()
	{
		var json = """
			{
				"asset": { "version": "2.0" },
				"scenes": [ { "nodes": [ 0, 3 ] } ],
				"nodes": [
					{ "name": "a", "mesh": 0, "children": [ 1, 2 ] },
					{ "name": "b", "mesh": 0 },
					{ "name": "c", "mesh": 0 },
					{ "name": "d", "mesh": 0 }
				],
				"meshes": [ { "primitives": [] } ]
			}
			""";

		var file = GltfFile.Read( Encoding.UTF8.GetBytes( json ), _ => throw new FileNotFoundException() );
		var names = new List<string>();
		foreach ( var (node, _) in GltfModels.MeshNodes( file.Document ) )
		{
			names.Add( node.Name );
		}

		CollectionAssert.AreEqual( new[] { "a", "b", "c", "d" }, names );
	}

	/// <summary>Animation keys: held outside them, and between them linear, step, shortest-arc rotation or cubic spline.</summary>
	[TestMethod]
	public void AnimationSampling()
	{
		var linear = new GltfModels.Channel( [0, 1], [0, 0, 0, 2, 4, 6], 3, "LINEAR" );
		CollectionAssert.AreEqual( new float[] { 1, 2, 3 }, GltfModels.Sample( linear, 0.5f ) );
		CollectionAssert.AreEqual( new float[] { 0, 0, 0 }, GltfModels.Sample( linear, -1 ) );
		CollectionAssert.AreEqual( new float[] { 2, 4, 6 }, GltfModels.Sample( linear, 2 ) );

		var step = linear with { Interpolation = "STEP" };
		CollectionAssert.AreEqual( new float[] { 0, 0, 0 }, GltfModels.Sample( step, 0.99f ) );

		// Identity to a quarter turn about Y: halfway is an eighth
		var half = MathF.Sqrt( 0.5f );
		var rotation = GltfModels.Sample( new GltfModels.Channel( [0, 1], [0, 0, 0, 1, 0, half, 0, half], 4, "LINEAR" ), 0.5f );
		Assert.AreEqual( MathF.Sin( MathF.PI / 8 ), rotation[1], 1e-5f );
		Assert.AreEqual( MathF.Cos( MathF.PI / 8 ), rotation[3], 1e-5f );

		// Keys of in tangent, value, out tangent: from 0 leaving at slope 1 to 0, two seconds apart. Halfway the out
		// tangent, scaled by the time between keys, gives (s^3 - 2s^2 + s) * 2 = 0.25
		var cubic = new GltfModels.Channel( [0, 2], [0, 0, 1, 0, 0, 0], 1, "CUBICSPLINE" );
		Assert.AreEqual( 0.25f, GltfModels.Sample( cubic, 1 )[0], 1e-6f );
		Assert.AreEqual( 0f, GltfModels.Sample( cubic, 2 )[0] );
	}

	[TestMethod]
	public void JsonWithDataUriAndNormalizedColours()
	{
		byte[] colours = [255, 0, 128, 255];
		var uri = "data:application/octet-stream;base64," + Convert.ToBase64String( colours );

		var json = $$"""
			{
				"asset": { "version": "2.0" },
				"buffers": [ { "uri": "{{uri}}", "byteLength": 4 } ],
				"bufferViews": [ { "buffer": 0, "byteLength": 4 } ],
				"accessors": [ { "bufferView": 0, "componentType": 5121, "normalized": true, "count": 1, "type": "VEC4" } ]
			}
			""";

		var file = GltfFile.Read( Encoding.UTF8.GetBytes( json ), _ => throw new FileNotFoundException() );
		var colour = file.ReadFloats( 0, out _ );

		Assert.AreEqual( 1f, colour[0] );
		Assert.AreEqual( 0f, colour[1] );
		Assert.AreEqual( 128 / 255f, colour[2], 1e-6f );
	}
}
