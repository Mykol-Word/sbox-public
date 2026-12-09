using System;

namespace Resources;

[TestClass]
public class PbrTests
{
	/// <summary>
	/// Normals packed hemi-octahedrally come back as standard.shader decodes them: flat is exactly 128, 128, the rest
	/// within a degree.
	/// </summary>
	[TestMethod]
	public void HemiOctahedralNormalsDecodeAsTheShaderDoes()
	{
		Assert.AreEqual( ((byte)128, (byte)128), PbrTextures.HemiOctahedron( new Vector3( 0, 0, 1 ) ) );

		foreach ( var normal in new[] { new Vector3( 1, 0, 1 ), new Vector3( -0.3f, 0.8f, 0.5f ), new Vector3( 0.2f, -0.9f, 0.1f ) } )
		{
			var (r, g) = PbrTextures.HemiOctahedron( normal.Normal );

			// standard.shader's HemiOctahedron
			var x = r / 255f + g / 255f - 1.00392163f;
			var y = r / 255f - g / 255f;
			var decoded = new Vector3( x, y, 1 - MathF.Abs( x ) - MathF.Abs( y ) ).Normal;

			var degrees = MathF.Acos( Math.Clamp( Vector3.Dot( decoded, normal.Normal ), -1, 1 ) ) * 180 / MathF.PI;
			Assert.IsTrue( degrees < 1, $"{normal}: {degrees} degrees off" );
		}
	}
}
