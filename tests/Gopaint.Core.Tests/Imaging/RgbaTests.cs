using Gopaint.Core.Imaging;

namespace Gopaint.Core.Tests.Imaging;

public class RgbaTests
{
    [Fact]
    public void Pack_MatchesGodotRgba8ByteOrder()
    {
        uint p = Rgba.Pack(1, 2, 3, 4);
        var bytes = BitConverter.GetBytes(p);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
    }

    [Fact]
    public void Div255_IsExactRounding()
    {
        for (uint x = 0; x <= 255 * 255; x++)
            Assert.Equal((uint)Math.Round(x / 255.0, MidpointRounding.AwayFromZero), Rgba.Div255(x));
    }

    [Theory]
    [InlineData(255, 0, 0, 128)]
    [InlineData(10, 200, 77, 255)]
    [InlineData(255, 255, 255, 1)]
    public void Premultiply_ThenUnpremultiply_IsCloseToOriginal(byte r, byte g, byte b, byte a)
    {
        uint straight = Rgba.Pack(r, g, b, a);
        uint back = Rgba.Unpremultiply(Rgba.Premultiply(straight));
        Assert.Equal(a, Rgba.A(back));
        int tolerance = 255 / a + 1; // precision lost at low alpha
        Assert.InRange(Rgba.R(back), r - tolerance, r + tolerance);
        Assert.InRange(Rgba.G(back), g - tolerance, g + tolerance);
        Assert.InRange(Rgba.B(back), b - tolerance, b + tolerance);
    }

    [Fact]
    public void Premultiply_TransparentIsZero() =>
        Assert.Equal(0u, Rgba.Premultiply(Rgba.Pack(255, 128, 3, 0)));
}
