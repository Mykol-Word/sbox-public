using System.IO;

namespace Sandbox.TextureLoader;

/// <summary>
/// Textures from KTX 2.0 files: their texels or blocks and mips as stored, nothing decoded or made.
/// </summary>
internal static class Ktx2
{
	internal static bool IsAppropriate( string path )
	{
		var extension = Path.GetExtension( path.Split( '?' )[0] );
		return extension.Equals( ".ktx2", StringComparison.OrdinalIgnoreCase );
	}

	public static Texture Load( BaseFileSystem filesystem, string filename, bool warnOnMissing = true )
	{
		try
		{
			var file = Ktx2Texture.Read( filesystem.ReadAllBytes( filename ) );
			return Create( file, filename );
		}
		catch ( FileNotFoundException e )
		{
			if ( warnOnMissing ) Log.Warning( $"Ktx2.Load: {filename} not found ({e.Message})" );
		}
		catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException or IOException )
		{
			Log.Warning( $"Couldn't load the texture {filename}: {e.Message}" );
		}

		return null;
	}

	/// <summary>
	/// The texture, its whole mip chain given to the renderer at once: smallest mip first, as it takes chains. Static, or
	/// the engine takes the data's start as the first mip and makes the rest.
	/// </summary>
	public static Texture Create( Ktx2Texture file, string name )
	{
		var total = 0;
		foreach ( var mip in file.Mips )
		{
			total += mip.Length;
		}

		var data = new byte[total];
		var at = 0;

		for ( var mip = file.Mips.Count - 1; mip >= 0; mip-- )
		{
			file.Mips[mip].CopyTo( data, at );
			at += file.Mips[mip].Length;
		}

		return Texture.Create( file.Width, file.Height, file.Format.ToImageFormat() )
			.WithMips( file.Mips.Count )
			.WithStaticUsage()
			.WithData( data )
			.WithName( name )
			.Finish();
	}
}
