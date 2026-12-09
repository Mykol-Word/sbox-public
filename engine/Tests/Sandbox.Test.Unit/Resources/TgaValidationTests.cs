namespace ResourceTests;

[TestClass]
public class TgaValidationTests
{
	static byte[] Tga( int imageType, int width, int height, int pixelSize, byte[] payload, int colormapLength = 0 ) =>
	[
		0, 0, (byte)imageType,
		0, 0, (byte)(colormapLength & 0xff), (byte)(colormapLength >> 8), 0,
		0, 0, 0, 0,
		(byte)(width & 0xff), (byte)(width >> 8),
		(byte)(height & 0xff), (byte)(height >> 8),
		(byte)pixelSize, 0x20,
		.. payload
	];

	[TestMethod]
	public void ValidPayloadsAreAccepted()
	{
		Assert.IsNotNull( TgaDecoder.Decode( Tga( 2, 2, 2, 32, new byte[16] ), out _, out _ ) );
		Assert.IsNotNull( TgaDecoder.Decode( Tga( 10, 4, 1, 24, [0x83, 1, 2, 3] ), out _, out _ ) );
		Assert.IsNotNull( TgaDecoder.Decode( Tga( 10, 1, 1, 16, [0, 1, 2] ), out _, out _ ) );
	}

	[TestMethod]
	public void TruncatedPayloadsAreRejected()
	{
		Assert.IsNull( TgaDecoder.Decode( Tga( 2, 2, 2, 32, new byte[15] ), out _, out _ ) );
		Assert.IsNull( TgaDecoder.Decode( Tga( 10, 128, 1, 32, [0x7f, 1, 2, 3, 4] ), out _, out _ ) );
		Assert.IsNull( TgaDecoder.Decode( Tga( 10, 4, 1, 32, [0x83, 1, 2] ), out _, out _ ) );
	}

	[TestMethod]
	public void OversizedImagesAreRejected()
	{
		Assert.IsNull( TgaDecoder.Decode( Tga( 2, 65535, 65535, 32, new byte[16] ), out _, out _ ) );
	}

	[TestMethod]
	public void CreateFromMalformedRleReturnsNull()
	{
		using var bitmap = Bitmap.CreateFromTgaBytes( Tga( 10, 128, 128, 32, [0x7f, 1, 2, 3, 4] ) );
		Assert.IsNull( bitmap );
	}

	/// <summary>
	/// A 2x2 colour-mapped image, run length encoded, stored bottom row first: its palette looked up, its packets expanded
	/// and its rows turned top first.
	/// </summary>
	[TestMethod]
	public void ColourMappedRunLengthBottomUp()
	{
		byte[] tga =
		[
			0, 1, 9, // no id, a colour map, colour-mapped and run length encoded
			0, 0, 2, 0, 24, // map from 0, 2 entries of 24 bits
			0, 0, 0, 0, // origin
			2, 0, 2, 0, 8, 0, // 2x2, 8-bit indices, bottom row first
			0, 0, 255, 255, 0, 0, // the map: red, blue (BGR)
			0x81, 0, // bottom row: a run of 2 of index 0
			0x01, 1, 0, // top row: 2 as they are, index 1 then 0
		];

		var rgba = TgaDecoder.Decode( tga, out var width, out var height );

		Assert.AreEqual( 2, width );
		Assert.AreEqual( 2, height );
		CollectionAssert.AreEqual( new byte[] { 0, 0, 255, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255 }, rgba );
	}

	/// <summary>
	/// 32-bit pixels are BGRA.
	/// </summary>
	[TestMethod]
	public void TrueColourIsBgra()
	{
		byte[] tga = [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 32, 0x28, 10, 20, 30, 40];

		CollectionAssert.AreEqual( new byte[] { 30, 20, 10, 40 }, TgaDecoder.Decode( tga, out _, out _ ) );
	}
}
