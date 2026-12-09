using Editor;
using Sandbox.ContentBuild;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace EditorTests;

[TestClass]
public class AssetGraphTests
{
	static readonly Dictionary<string, string> Types = new()
	{
		["vmdl"] = "vmdl",
		["vmat"] = "vmat",
		["vtex"] = "vtex",
		["png"] = "jpg",
		["fbx"] = "fbx",
		["anim"] = "anim",
		["skel"] = "skel",
		["prefab"] = "prefab",
		["gltf"] = "gltf",
		["pbrmat"] = "pbrmat",
	};

	sealed class Project : IDisposable
	{
		public readonly string Root = Directory.CreateTempSubdirectory( "assetgraph" ).FullName.Replace( '\\', '/' ) + "/";
		public string Records => Root + ".records/";
		public readonly AssetFactsCache Cache;
		public readonly AssetIndex Index;
		public readonly AssetGraph Graph;

		public Project()
		{
			Cache = AssetFactsCache.Load( Root + ".cache.json" );
			Index = new AssetIndex( [Root], x => Types.GetValueOrDefault( x ), ( meta, _ ) => Guid.Empty );
			Graph = new AssetGraph( Index, Cache, [(Root, Records)], "jpg" );
		}

		public string Write( string relative, string text = "" )
		{
			var path = Root + relative;
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			File.WriteAllText( path, text );
			return path;
		}

		public void Record( string source, string[] outputs, string[] inputs = null, string[] reads = null, bool declared = false )
		{
			var record = new AssetRecord { Source = source, Job = Guid.NewGuid().ToString( "N" ), Input = declared ? [1] : null };
			foreach ( var output in outputs ) record.Outputs[output] = new FileStamp( 1, 1, "1" );
			foreach ( var input in inputs ?? [] ) record.Inputs.Add( new InputStamp( Root + input, true, 0, 0, 0 ) );
			foreach ( var read in reads ?? [] ) record.Prerequisites.Add( new RecordedPrerequisite( Root + read, "1", read ) );

			Write( $".records/{Path.GetFileName( source )}.json", JsonSerializer.Serialize( record ) );
		}

		public void Build()
		{
			Index.Scan();
			Graph.Build();
		}

		public void Dispose() => Directory.Delete( Root, true );
	}

	[TestMethod]
	public void JsonSourcesNameWhatTheyLoad()
	{
		using var project = new Project();
		project.Write( "models/box.vmdl" );
		project.Write( "textures/wood.png" );
		project.Write( "things/a.prefab", """
			{
				"Model": "models/box.vmdl",
				"Image": "textures/wood.png",
				"Spawn": "prop:models/box.vmdl",
				"Missing": "models/gone.vmdl",
				"__type": "models/typename.vmdl",
				"Nav": { "$reference_type": "filereference", "path": "maps/a.navdata" }
			}
			""" );
		project.Build();

		// Images it names are read by its compile, not loaded with it
		CollectionAssert.AreEqual( new[] { "models/box.vmdl" }, project.Graph.References( "things/a.prefab", false ) );
		CollectionAssert.AreEqual( new[] { "models/gone.vmdl" }, project.Graph.Unrecognized( "things/a.prefab" ) );
		CollectionAssert.AreEqual( new[] { "maps/a.navdata" }, project.Graph.GameFiles( "things/a.prefab" ) );
		CollectionAssert.AreEqual( new[] { "things/a.prefab" }, project.Graph.Dependants( "models/box.vmdl", false ) );
	}

	/// <summary>
	/// A glTF's files are beside it, as its loader reads them, and its base colour image's compressed texture ships too.
	/// Its materials are used if they're there and never missing: without one, it draws its own base colour.
	/// </summary>
	[TestMethod]
	public void GltfModelsUseTheirMaterialsAndFiles()
	{
		using var project = new Project();
		project.Write( "materials/wood.vmat" );
		project.Write( "models/crate.gltf", """
			{
				"asset": { "version": "2.0" },
				"buffers": [ { "uri": "crate.bin", "byteLength": 1 }, { "uri": "data:application/octet-stream;base64,AA==", "byteLength": 1 } ],
				"images": [ { "uri": "../textures/wood%20grain.png" } ],
				"textures": [ { "source": 0 } ],
				"materials": [ { "name": "wood" }, { "name": "Material.001", "pbrMetallicRoughness": { "baseColorTexture": { "index": 0 } } } ]
			}
			""" );
		project.Build();

		CollectionAssert.AreEqual( new[] { "materials/wood.vmat" }, project.Graph.References( "models/crate.gltf", false ) );
		CollectionAssert.AreEqual( Array.Empty<string>(), project.Graph.Unrecognized( "models/crate.gltf" ) );
		CollectionAssert.AreEqual( new[] { "models/crate.bin", "textures/wood grain.png", "textures/wood grain.png.bc7.ktx2" }, project.Graph.GameFiles( "models/crate.gltf" ) );
	}

	/// <summary>
	/// A .pbrmat's images are beside it and ship with it, and so do the textures packed from them.
	/// </summary>
	[TestMethod]
	public void PbrMaterialsShipTheirImagesAndTextures()
	{
		using var project = new Project();
		project.Write( "materials/wood.pbrmat", """
			{
				"baseColorTexture": "wood_color.png",
				"metallicRoughnessTexture": "wood_mr.png",
				"normalTexture": "../textures/wood_normal.png"
			}
			""" );
		project.Build();

		CollectionAssert.AreEqual( new[]
		{
			"materials/wood_color.png", "materials/wood_mr.png", "textures/wood_normal.png",
			"materials/wood.pbrmat.color.ktx2", "materials/wood.pbrmat.normal.ktx2",
		}, project.Graph.GameFiles( "materials/wood.pbrmat" ) );
	}

	[TestMethod]
	public void RecordsRelateCompilesToWhatTheyReadAndMade()
	{
		using var project = new Project();
		project.Write( "materials/wood.vmat" );
		project.Write( "materials/wood.vmat_c" );
		project.Write( "materials/wood_color.generated.vtex_c" );
		project.Write( "models/box.vmdl" );
		project.Write( "models/box.vmdl_c" );
		project.Write( "models/box_gib.vmdl_c" );
		project.Write( "anims/run.anim" );
		project.Write( "anims/body.skel" );
		project.Write( "anims/body.skel_c" );
		project.Write( "anims/body.fbx" );

		project.Record( "materials/wood_color.generated.vtex", ["materials/wood_color.generated.vtex_c"], declared: true );
		project.Record( "materials/wood.vmat", ["materials/wood.vmat_c"], reads: ["materials/wood_color.generated.vtex_c"] );
		project.Record( "models/box.vmdl", ["models/box.vmdl_c", "models/box_gib.vmdl_c"], reads: ["materials/wood.vmat_c"] );
		project.Record( "anims/run.anim", ["anims/run.anim_c"], inputs: ["anims/run.anim", "anims/body.skel", "anims/body.fbx"] );
		project.Build();

		// A texture the material's compile declared, and a model the model's compile wrote, are their children
		CollectionAssert.AreEqual( new[] { "materials/wood.vmat" }, project.Graph.Parents( "materials/wood_color.generated.vtex", false ) );
		CollectionAssert.AreEqual( new[] { "models/box.vmdl" }, project.Graph.Parents( "models/box_gib.vmdl", false ) );
		CollectionAssert.AreEquivalent( new[] { "materials/wood.vmat", "models/box_gib.vmdl" }, project.Graph.References( "models/box.vmdl", false ) );
		CollectionAssert.Contains( project.Graph.References( "models/box.vmdl", true ), "materials/wood_color.generated.vtex" );

		// An input that's compiled itself is loaded with it; a model source isn't
		CollectionAssert.AreEqual( new[] { "anims/body.skel" }, project.Graph.References( "anims/run.anim", false ) );
		CollectionAssert.AreEquivalent( new[] { "anims/body.skel", "anims/body.fbx" }, project.Graph.CompileInputs( "anims/run.anim" ) );
	}

	[TestMethod]
	public void CachedFactsHoldWhileTheFileIsUnchanged()
	{
		var folder = Directory.CreateTempSubdirectory( "assetcache" ).FullName;
		try
		{
			var cacheFile = Path.Combine( folder, "cache.json" );
			var reads = 0;
			FileFacts Read( string file )
			{
				reads++;
				return new FileFacts { References = [file] };
			}

			var cache = AssetFactsCache.Load( cacheFile );
			cache.Get( "a.prefab", new DiskStamp( 10, 100 ), Read );
			cache.Get( "a.prefab", new DiskStamp( 10, 100 ), Read );
			Assert.AreEqual( 1, reads );

			cache.Get( "a.prefab", new DiskStamp( 10, 200 ), Read );
			Assert.AreEqual( 2, reads );
			cache.Save();

			// The next session reads only what changed since
			var next = AssetFactsCache.Load( cacheFile );
			var facts = next.Get( "a.prefab", new DiskStamp( 10, 200 ), Read );
			Assert.AreEqual( 2, reads );
			CollectionAssert.AreEqual( new[] { "a.prefab" }, facts.References );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
