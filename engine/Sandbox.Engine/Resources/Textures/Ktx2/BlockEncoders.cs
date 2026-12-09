using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// The open-source block encoders the engine ships, called directly: bc7e (bc7enc) for BC7 and Intel's ISPC Texture
/// Compressor (ispc_texcomp) for BC1, BC3, BC4 and BC5. Block rows are encoded in parallel.
/// </summary>
internal static unsafe partial class BlockEncoders
{
	/// <summary>
	/// ISPC's <c>rgba_surface</c>: texels from <see cref="Pointer"/>, rows <see cref="Stride"/> bytes apart.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	struct Surface
	{
		public byte* Pointer;
		public int Width;
		public int Height;
		public int Stride;
	}

	[LibraryImport( "ispc_texcomp", EntryPoint = "CompressBlocksBC1" )]
	private static partial void CompressBc1( Surface* source, byte* blocks );

	[LibraryImport( "ispc_texcomp", EntryPoint = "CompressBlocksBC3" )]
	private static partial void CompressBc3( Surface* source, byte* blocks );

	[LibraryImport( "ispc_texcomp", EntryPoint = "CompressBlocksBC4" )]
	private static partial void CompressBc4( Surface* source, byte* blocks );

	[LibraryImport( "ispc_texcomp", EntryPoint = "CompressBlocksBC5" )]
	private static partial void CompressBc5( Surface* source, byte* blocks );

	[LibraryImport( "bc7enc", EntryPoint = "InitalizeModule" )]
	[return: MarshalAs( UnmanagedType.U1 )]
	private static partial bool InitializeBc7();

	[LibraryImport( "bc7enc", EntryPoint = "GetProfile_BC7" )]
	private static partial void GetBc7Profile( int profile, byte* parameters, [MarshalAs( UnmanagedType.U1 )] bool perceptual );

	[LibraryImport( "bc7enc", EntryPoint = "CompressBlocks" )]
	private static partial void CompressBc7( uint count, byte* blocks, uint* texels, byte* parameters );

	/// <summary>
	/// The size of bc7e's <c>bc7e_compress_block_params</c>, which its profile fills.
	/// </summary>
	const int Bc7ParametersBytes = 124;

	/// <summary>
	/// bc7e's "basic" profile, the one the engine's texture compile uses.
	/// </summary>
	const int Bc7Basic = 3;

	static readonly Lock bc7Lock = new();
	static bool bc7Ready;

	/// <summary>
	/// One mip's blocks from its RGBA8 texels. A size that isn't whole blocks is padded by repeating the last row and
	/// column. Perceptual weighs BC7's error for colour seen in sRGB.
	/// </summary>
	public static byte[] Encode( Ktx2Format format, ReadOnlySpan<byte> rgba, int width, int height, bool perceptual )
	{
		var texels = Padded( rgba, width, height, out var paddedWidth, out var paddedHeight );
		var across = paddedWidth / 4;
		var rows = paddedHeight / 4;
		var rowBytes = across * format.BlockBytes();
		var blocks = new byte[rowBytes * rows];

		if ( format is Ktx2Format.Bc7 or Ktx2Format.Bc7Srgb )
		{
			var parameters = Bc7Parameters( perceptual );
			Parallel.For( 0, rows, row => EncodeBc7Row( texels, paddedWidth, row, parameters, blocks.AsSpan( row * rowBytes, rowBytes ) ) );
			return blocks;
		}

		var channels = ChannelsOf( format );
		var plane = channels == 4 ? texels : Channels( texels, channels );
		Parallel.For( 0, rows, row => EncodeIspcRow( format, plane, paddedWidth, channels, row, blocks.AsSpan( row * rowBytes, rowBytes ) ) );

		return blocks;
	}

	static void EncodeIspcRow( Ktx2Format format, byte[] plane, int width, int channels, int row, Span<byte> blocks )
	{
		var stride = width * channels;

		fixed ( byte* texels = plane )
		fixed ( byte* destination = blocks )
		{
			var surface = new Surface { Pointer = texels + row * 4 * stride, Width = width, Height = 4, Stride = stride };

			if ( format is Ktx2Format.Bc1 or Ktx2Format.Bc1Srgb ) CompressBc1( &surface, destination );
			else if ( format is Ktx2Format.Bc3 or Ktx2Format.Bc3Srgb ) CompressBc3( &surface, destination );
			else if ( format == Ktx2Format.Bc4 ) CompressBc4( &surface, destination );
			else if ( format == Ktx2Format.Bc5 ) CompressBc5( &surface, destination );
			else throw new NotSupportedException( $"Encoding {format}" );
		}
	}

	/// <summary>
	/// Bytes a texel ISPC takes: one for BC4, two for BC5, else RGBA.
	/// </summary>
	static int ChannelsOf( Ktx2Format format ) => format switch
	{
		Ktx2Format.Bc4 => 1,
		Ktx2Format.Bc5 => 2,
		_ => 4,
	};

	/// <summary>
	/// A row of BC7 blocks: bc7e takes each block's 16 texels together, row by row within the block.
	/// </summary>
	static void EncodeBc7Row( byte[] texels, int width, int row, byte[] parameters, Span<byte> blocks )
	{
		var across = width / 4;
		var gathered = new uint[across * 16];
		var source = MemoryMarshal.Cast<byte, uint>( texels.AsSpan() );

		for ( var block = 0; block < across; block++ )
		{
			for ( var y = 0; y < 4; y++ )
			{
				var from = source.Slice( (row * 4 + y) * width + block * 4, 4 );
				from.CopyTo( gathered.AsSpan( block * 16 + y * 4, 4 ) );
			}
		}

		fixed ( uint* input = gathered )
		fixed ( byte* output = blocks )
		fixed ( byte* settings = parameters )
		{
			CompressBc7( (uint)across, output, input, settings );
		}
	}

	static byte[] Bc7Parameters( bool perceptual )
	{
		lock ( bc7Lock )
		{
			if ( !bc7Ready ) bc7Ready = InitializeBc7();
		}

		var parameters = new byte[Bc7ParametersBytes];
		fixed ( byte* settings = parameters )
		{
			GetBc7Profile( Bc7Basic, settings, perceptual );
		}

		return parameters;
	}

	/// <summary>
	/// The texels with the width and height rounded up to whole blocks, the last column and row repeated into the rest.
	/// </summary>
	static byte[] Padded( ReadOnlySpan<byte> rgba, int width, int height, out int paddedWidth, out int paddedHeight )
	{
		paddedWidth = (width + 3) / 4 * 4;
		paddedHeight = (height + 3) / 4 * 4;

		var padded = new byte[paddedWidth * paddedHeight * 4];
		var source = MemoryMarshal.Cast<byte, uint>( rgba );
		var destination = MemoryMarshal.Cast<byte, uint>( padded.AsSpan() );

		for ( var y = 0; y < paddedHeight; y++ )
		{
			var from = source.Slice( Math.Min( y, height - 1 ) * width, width );
			var to = destination.Slice( y * paddedWidth, paddedWidth );

			from.CopyTo( to );
			to[width..].Fill( from[^1] );
		}

		return padded;
	}

	/// <summary>
	/// The first one or two channels of RGBA8 texels, packed.
	/// </summary>
	static byte[] Channels( byte[] rgba, int channels )
	{
		var texels = rgba.Length / 4;
		var plane = new byte[texels * channels];

		for ( var i = 0; i < texels; i++ )
		{
			for ( var c = 0; c < channels; c++ )
			{
				plane[i * channels + c] = rgba[i * 4 + c];
			}
		}

		return plane;
	}
}
