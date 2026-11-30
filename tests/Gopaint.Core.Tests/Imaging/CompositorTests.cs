using Gopaint.Core.Imaging;

namespace Gopaint.Core.Tests.Imaging;

public class CompositorTests
{
    private static readonly TileCoord Origin = new(0, 0);

    private static ReadOnlyMemory<uint> Solid(uint premul)
    {
        var t = new Tile();
        t.WritablePixels.Fill(premul);
        return t.Memory;
    }

    private static uint Composite(params CompositeLayer[] layers)
    {
        var dst = new uint[Tile.PixelCount];
        Compositor.CompositeTile(layers, dst);
        Assert.All(dst, p => Assert.Equal(dst[0], p)); // solid inputs → uniform output
        return dst[0];
    }

    [Fact]
    public void NoLayers_IsTransparent() => Assert.Equal(0u, Composite());

    [Fact]
    public void MissingTiles_AreTransparent() =>
        Assert.Equal(0u, Composite(CompositeLayer.FromGrid(new SparseTileGrid(), Origin, 1f, BlendMode.Normal)));

    [Fact]
    public void OpaqueTop_ReplacesBottom()
    {
        uint red = Rgba.Pack(255, 0, 0, 255), blue = Rgba.Pack(0, 0, 255, 255);
        Assert.Equal(blue, Composite(new(Solid(red), 1f, BlendMode.Normal), new(Solid(blue), 1f, BlendMode.Normal)));
    }

    [Fact]
    public void HalfTransparentRed_OverOpaqueBlue()
    {
        uint blue = Rgba.Pack(0, 0, 255, 255);
        uint halfRed = Rgba.Premultiply(Rgba.Pack(255, 0, 0, 128)); // (128,0,0,128)
        uint result = Composite(new(Solid(blue), 1f, BlendMode.Normal), new(Solid(halfRed), 1f, BlendMode.Normal));
        Assert.Equal(Rgba.Pack(128, 0, 127, 255), result);
    }

    [Fact]
    public void LayerOpacity_ScalesSource()
    {
        uint white = Rgba.Pack(255, 255, 255, 255);
        uint result = Composite(new CompositeLayer(Solid(white), 0.5f, BlendMode.Normal));
        Assert.Equal(Rgba.Pack(128, 128, 128, 128), result);
    }

    [Fact]
    public void ZeroOpacity_IsSkipped()
    {
        uint white = Rgba.Pack(255, 255, 255, 255);
        Assert.Equal(0u, Composite(new CompositeLayer(Solid(white), 0f, BlendMode.Normal)));
    }

    [Fact]
    public void OutputStaysValidPremultiplied()
    {
        // Random premultiplied stacks must never produce a channel greater than alpha.
        var rng = new Random(1234);
        for (int trial = 0; trial < 200; trial++)
        {
            var layers = new CompositeLayer[3];
            for (int i = 0; i < layers.Length; i++)
            {
                uint p = Rgba.Premultiply(Rgba.Pack((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256)));
                layers[i] = new CompositeLayer(Solid(p), (float)rng.NextDouble(), BlendMode.Normal);
            }
            uint r = Composite(layers);
            Assert.True(Rgba.R(r) <= Rgba.A(r) && Rgba.G(r) <= Rgba.A(r) && Rgba.B(r) <= Rgba.A(r), $"invalid premul {r:X8}");
        }
    }
}
