using Editor;
using System;
using System.Collections.Generic;
using System.IO;

namespace EditorTests;

[TestClass]
public class AssetIndexTests
{
	static readonly Dictionary<string, string> Types = new()
	{
		["vmdl"] = "vmdl",
		["png"] = "jpg",
		["jpg"] = "jpg",
		["wav"] = "vsnd",
		["vsnd"] = "vsnd",
		["vmap"] = "vmap",
	};

	static AssetIndex Index( params string[] roots ) => new( roots, x => Types.GetValueOrDefault( x ), ( meta, _ ) => AssetFacts.ReadMeta( meta ).Guid ?? Guid.Empty );

	static string Write( string root, string relative, string text = "" )
	{
		var path = Path.Combine( root, relative );
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		File.WriteAllText( path, text );
		return path;
	}

	[TestMethod]
	public void SourceAndCompiledFileAreOneAssetNamedByItsType()
	{
		var root = Directory.CreateTempSubdirectory( "assetindex" ).FullName;
		try
		{
			Write( root, "Sounds/Pop.wav" );
			Write( root, "sounds/pop.vsnd_c" );
			Write( root, "sounds/pop.wav.meta", """{ "guid": "6b3e14b9-d417-4bd6-9e59-082929a14218" }""" );
			Write( root, "textures/wood.png" );
			Write( root, "maps/dm.vpk" );

			var index = Index( root );
			index.Scan();

			var pop = index.Find( "sounds/pop.vsnd" );
			Assert.IsNotNull( pop );
			Assert.AreSame( pop, index.Find( "sounds/pop.wav" ) );
			Assert.AreSame( pop, index.Find( Path.Combine( root, "Sounds", "Pop.wav" ) ) );
			Assert.AreSame( pop, index.Find( Guid.Parse( "6b3e14b9-d417-4bd6-9e59-082929a14218" ) ) );
			Assert.IsTrue( pop.Compiled.EndsWith( "sounds/pop.vsnd_c", StringComparison.OrdinalIgnoreCase ) );
			Assert.AreEqual( "sounds/pop.wav", pop.RelativePath );

			Assert.AreEqual( "jpg", index.Find( "textures/wood.jpg" )?.Type );

			// A map's .vpk is only its compiled file beside its .vmap
			Assert.IsNull( index.Find( "maps/dm.vmap" ) );
			Assert.AreEqual( 2, index.All.Count );
		}
		finally
		{
			Directory.Delete( root, true );
		}
	}

	[TestMethod]
	public void FirstRootTakesASharedPathUntilItsFileGoes()
	{
		var first = Directory.CreateTempSubdirectory( "assetindex" ).FullName;
		var second = Directory.CreateTempSubdirectory( "assetindex" ).FullName;
		try
		{
			var shadowing = Write( first, "models/box.vmdl" );
			Write( second, "models/box.vmdl" );

			var index = Index( first, second );
			index.Scan();
			Assert.IsTrue( index.Find( "models/box.vmdl" ).Root.StartsWith( first.Replace( '\\', '/' ) ) );

			File.Delete( shadowing );
			CollectionAssert.AreEqual( new[] { "models/box.vmdl" }, index.Refresh( shadowing ) );
			Assert.IsTrue( index.Find( "models/box.vmdl" ).Root.StartsWith( second.Replace( '\\', '/' ) ) );
			Assert.IsNull( index.Find( shadowing ) );
			Assert.AreEqual( 1, index.OfType( "vmdl" ).Count() );
		}
		finally
		{
			Directory.Delete( first, true );
			Directory.Delete( second, true );
		}
	}

	[TestMethod]
	public void RefreshFollowsFilesAndFolders()
	{
		var root = Directory.CreateTempSubdirectory( "assetindex" ).FullName;
		try
		{
			var index = Index( root );
			index.Scan();

			var model = Write( root, "models/box.vmdl" );
			index.Refresh( model );
			Assert.IsNotNull( index.Find( "models/box.vmdl" ) );

			var meta = Write( root, "models/box.vmdl.meta", """{ "guid": "0b886b8b-5f90-43f6-b263-97ef041f3305" }""" );
			index.Refresh( meta );
			Assert.AreEqual( Guid.Parse( "0b886b8b-5f90-43f6-b263-97ef041f3305" ), index.Find( "models/box.vmdl" ).Guid );

			// A folder that turns up with files in it, then goes
			Write( root, "props/chair.vmdl" );
			Write( root, "props/chair.vmdl_c" );
			index.Refresh( Path.Combine( root, "props" ) );
			Assert.IsNotNull( index.Find( "props/chair.vmdl" )?.Compiled );

			Directory.Delete( Path.Combine( root, "props" ), true );
			index.Refresh( Path.Combine( root, "props" ) );
			Assert.IsNull( index.Find( "props/chair.vmdl" ) );
			Assert.AreEqual( 1, index.All.Count );
		}
		finally
		{
			Directory.Delete( root, true );
		}
	}
}
