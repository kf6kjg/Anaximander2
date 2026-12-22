namespace Anaximander.Tiles3D {
	/// <summary>
	/// The 3D tileset's drape density (ADR 0067, which supersedes in part ADR 0058's "the drape follows <c>PixelScale</c>"): a region tile's drape
	/// is a constant 0.25 m per texel, 1024 pixels over the region's 256 m, whatever <c>MapTileInfo.PixelScale</c> is, as fine as the structure
	/// atlases (ADR 0063) and as the viewer's 12 m terrain repeat needs (48 texels). The drape is stored as a JPEG at quality 85. The 2D tiles and the parents' drapes keep following
	/// <c>PixelScale</c>: a parent still averages its children's drapes into its quadrants.
	/// </summary>
	internal static class DrapeDensity {
		/// <summary>Metres of ground under one texel of a region tile's drape.</summary>
		internal const double MetresPerTexel = 0.25;
		/// <summary>A region tile's drape, pixels on a side: the region's 256 m at <see cref="MetresPerTexel"/>.</summary>
		internal const int RegionLeafPixels = 1024;
		/// <summary>The quality of the JPEG every drape is stored as (ADR 0067; Skia's default 4:2:0 subsampling).</summary>
		internal const int JpegQuality = 85;
		/// <summary>The encoding of the drape and the structure pages in the region's reuse key (format, then the drape's settings): 3 is KTX2 (ADR 0096), 2 is a JPEG drape
		/// and PNG pages, which a build without the texture modules writes, 1 was a PNG drape. Raise it with any other setting of <see cref="BasisTextures"/>. A published tile of another encoding is never reused, so each
		/// region is drawn again once when the modules come or go.</summary>
		internal static (int Format, int Settings) EncodingId(bool ktx2) => ktx2 ? (3, BasisTextures.StripRows) : (2, JpegQuality);
	}
}
