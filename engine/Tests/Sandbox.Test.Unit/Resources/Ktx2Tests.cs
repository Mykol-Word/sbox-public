using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Resources;

[TestClass]
public class Ktx2Tests
{
	/// <summary>
	/// An 8x4 BC7 sRGB texture with its three mips: two blocks, then one, then one.
	/// </summary>
	static Ktx2Texture Bc7Texture()
	{
		var mips = new List<byte[]> { new byte[32], new byte[16], new byte[16] };
		for ( var mip = 0; mip < mips.Count; mip++ )
		{
			Array.Fill( mips[mip], (byte)(mip + 1) );
		}

		return new Ktx2Texture
		{
			Format = Ktx2Format.Bc7Srgb,
			Width = 8,
			Height = 4,
			Mips = mips,
			Values = new() { ["KTXwriter"] = "s&box", ["sbox.source"] = "abc" },
		};
	}

	[TestMethod]
	public void RoundTrip()
	{
		var read = Ktx2Texture.Read( Bc7Texture().Write() );

		Assert.AreEqual( Ktx2Format.Bc7Srgb, read.Format );
		Assert.AreEqual( 8, read.Width );
		Assert.AreEqual( 4, read.Height );
		Assert.AreEqual( 3, read.Mips.Count );
		CollectionAssert.AreEqual( Bc7Texture().Mips[0], read.Mips[0] );
		CollectionAssert.AreEqual( Bc7Texture().Mips[2], read.Mips[2] );
		Assert.AreEqual( "abc", read.Values["sbox.source"] );
	}

	/// <summary>
	/// What other KTX2 readers rely on: the level index lists the largest mip first but the data is smallest first, each
	/// level at a multiple of the block size, the descriptor is the spec's for BC7 sRGB, and with no key/value data its
	/// offset is 0 (Khronos' validator, error 3023).
	/// </summary>
	[TestMethod]
	public void LayoutIsTheSpecs()
	{
		var file = Bc7Texture().Write();
		ulong Offset( int mip ) => BinaryPrimitives.ReadUInt64LittleEndian( file.AsSpan( 80 + 24 * mip ) );

		Assert.IsTrue( Offset( 2 ) < Offset( 1 ) && Offset( 1 ) < Offset( 0 ) );
		Assert.AreEqual( 0ul, Offset( 2 ) % 16 );
		Assert.AreEqual( (ulong)file.Length, Offset( 0 ) + 32 );

		var dfdOffset = BinaryPrimitives.ReadInt32LittleEndian( file.AsSpan( 48 ) );
		byte[] descriptor =
		[
			44, 0, 0, 0, // total size
			0, 0, 0, 0, // Khronos, basic block
			2, 0, 40, 0, // version 2, 40 bytes
			134, 1, 2, 0, // BC7, BT.709, sRGB, straight alpha
			3, 3, 0, 0, // 4x4 blocks
			16, 0, 0, 0, 0, 0, 0, 0, // 16 bytes a block
			0, 0, 127, 0, // bits 0 to 127, the colour channel
			0, 0, 0, 0, // at the block's origin
			0, 0, 0, 0, 255, 255, 255, 255, // lower and upper
		];

		CollectionAssert.AreEqual( descriptor, file.AsSpan( dfdOffset, descriptor.Length ).ToArray() );

		var texture = Bc7Texture();
		texture.Values.Clear();
		var bare = texture.Write();
		Assert.AreEqual( 0, BinaryPrimitives.ReadInt32LittleEndian( bare.AsSpan( 56 ) ) );
		Assert.AreEqual( 0, BinaryPrimitives.ReadInt32LittleEndian( bare.AsSpan( 60 ) ) );
		Assert.AreEqual( 3, Ktx2Texture.Read( bare ).Mips.Count );
	}

	/// <summary>
	/// Colour mips average light, not sRGB bytes: black and white make 188, not 128. Data averages as stored.
	/// </summary>
	[TestMethod]
	public void ColourMipsAverageInLinearLight()
	{
		Color32[] texels = [new( 0, 0, 0 ), new( 255, 255, 255 ), new( 0, 0, 0 ), new( 255, 255, 255 )];

		Assert.AreEqual( 188, TextureEncoder.Halve( texels, 2, 2, TextureKind.Color )[0].r );
		Assert.AreEqual( 128, TextureEncoder.Halve( texels, 2, 2, TextureKind.Mask )[0].r );
	}
}
