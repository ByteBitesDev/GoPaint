using Gopaint.Core.Imaging;

namespace Gopaint.Core.Tests.Imaging;

/// <summary>Blend modes and clipping in <see cref="Compositor"/>, checked against a float W3C reference.</summary>
public class BlendModeTests
{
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
        return dst[0];
    }

    private static double B(BlendMode mode, double cb, double cs) => mode switch
    {
        BlendMode.Normal => cs,
        BlendMode.Multiply => cs * cb,
        BlendMode.Screen => cs + cb - cs * cb,
        BlendMode.Overlay => cb <= 0.5 ? 2 * cs * cb : 1 - 2 * (1 - cs) * (1 - cb),
        BlendMode.Darken => Math.Min(cs, cb),
        BlendMode.Lighten => Math.Max(cs, cb),
        BlendMode.Add => Math.Min(1, cs + cb),
        BlendMode.Difference => Math.Abs(cs - cb),
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    /// <summary>W3C separable blending + source-over on premultiplied doubles.</summary>
    private static (double R, double G, double B, double A) Reference(BlendMode mode, uint s, uint d)
    {
        double sa = Rgba.A(s) / 255.0, ba = Rgba.A(d) / 255.0;
        double Ch(byte cs8, byte cb8)
        {
            double cs = cs8 / 255.0, cb = cb8 / 255.0;
            double Cs = sa > 0 ? cs / sa : 0, Cb = ba > 0 ? cb / ba : 0;
            return cs * (1 - ba) + cb * (1 - sa) + sa * ba * B(mode, Cb, Cs);
        }
        return (Ch(Rgba.R(s), Rgba.R(d)), Ch(Rgba.G(s), Rgba.G(d)), Ch(Rgba.B(s), Rgba.B(d)), sa + ba - sa * ba);
    }

    public static TheoryData<BlendMode> AllModes()
    {
        var data = new TheoryData<BlendMode>();
        foreach (var m in Enum.GetValues<BlendMode>()) data.Add(m);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Mode_MatchesFloatReference_AndStaysValidPremultiplied(BlendMode mode)
    {
        var rng = new Random(42 + (int)mode);
        for (int trial = 0; trial < 400; trial++)
        {
            uint Random() => Rgba.Premultiply(Rgba.Pack((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256),
                (byte)(rng.Next(4) == 0 ? 255 : rng.Next(256))));
            uint s = Random(), d = Random();
            uint r = Composite(new(Solid(d), 1f, BlendMode.Normal), new(Solid(s), 1f, mode));

            Assert.True(Rgba.R(r) <= Rgba.A(r) && Rgba.G(r) <= Rgba.A(r) && Rgba.B(r) <= Rgba.A(r), $"{mode}: invalid premul {r:X8}");
            var e = Reference(mode, s, d);
            // Premultiplied 8-bit inputs lose precision at low alpha; the reference unpremultiplies them exactly.
            Assert.InRange(Math.Abs(Rgba.A(r) - e.A * 255), 0, 1.01);
            Assert.InRange(Math.Abs(Rgba.R(r) - e.R * 255), 0, 2.01);
            Assert.InRange(Math.Abs(Rgba.G(r) - e.G * 255), 0, 2.01);
            Assert.InRange(Math.Abs(Rgba.B(r) - e.B * 255), 0, 2.01);
        }
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Mode_OverTransparent_IsSource_AndTransparentSource_IsNoOp(BlendMode mode)
    {
        uint p = Rgba.Premultiply(Rgba.Pack(200, 100, 50, 170));
        Assert.Equal(p, Composite(new CompositeLayer(Solid(p), 1f, mode)));
        Assert.Equal(p, Composite(new(Solid(p), 1f, BlendMode.Normal), new(Solid(0), 1f, mode)));
    }

    [Fact]
    public void Multiply_DarkensOpaque_KnownValues()
    {
        uint grey = Rgba.Pack(128, 128, 128, 255), white = Rgba.Pack(255, 255, 255, 255);
        Assert.Equal(grey, Composite(new(Solid(white), 1f, BlendMode.Normal), new(Solid(grey), 1f, BlendMode.Multiply)));
        uint red = Rgba.Pack(255, 0, 0, 255);
        Assert.Equal(Rgba.Pack(128, 0, 0, 255), Composite(new(Solid(red), 1f, BlendMode.Normal), new(Solid(grey), 1f, BlendMode.Multiply)));
    }

    [Fact]
    public void Clip_MasksByBaseAlpha()
    {
        uint blue = Rgba.Pack(0, 0, 255, 255);
        uint halfBase = Rgba.Premultiply(Rgba.Pack(255, 0, 0, 128));
        uint result = Composite(new(Solid(halfBase), 1f, BlendMode.Normal), new(Solid(blue), 1f, BlendMode.Normal, Clip: true));
        // Blue scaled to alpha 128 over the half-red base.
        uint expected = Composite(new(Solid(halfBase), 1f, BlendMode.Normal), new(Solid(blue), 128 / 255f, BlendMode.Normal));
        Assert.Equal(expected, result);
        Assert.Equal(192, (int)Rgba.A(result)); // ½ over ½
    }

    [Fact]
    public void Clip_ToEmptyBase_DrawsNothing()
    {
        uint paper = Rgba.Pack(250, 250, 250, 255), blue = Rgba.Pack(0, 0, 255, 255);
        uint result = Composite(
            new(Solid(paper), 1f, BlendMode.Normal),
            new(ReadOnlyMemory<uint>.Empty, 1f, BlendMode.Normal), // base with no tile / hidden
            new(Solid(blue), 1f, BlendMode.Normal, Clip: true));
        Assert.Equal(paper, result);
    }

    [Fact]
    public void Clip_WithNoBaseBelow_DrawsUnclipped()
    {
        uint blue = Rgba.Pack(0, 0, 255, 255);
        Assert.Equal(blue, Composite(new CompositeLayer(Solid(blue), 1f, BlendMode.Normal, Clip: true)));
    }

    [Fact]
    public void Clip_BaseAtZeroOpacity_StillMasks()
    {
        uint blue = Rgba.Pack(0, 0, 255, 255), red = Rgba.Pack(255, 0, 0, 255);
        uint result = Composite(new(Solid(red), 0f, BlendMode.Normal), new(Solid(blue), 1f, BlendMode.Normal, Clip: true));
        Assert.Equal(blue, result);
    }

    [Fact]
    public void Clip_StackedClippedLayers_ShareTheSameBase()
    {
        // Base is opaque only on the left half; two clipped layers above it must both stop at that edge.
        var baseTile = new Tile();
        for (int y = 0; y < Tile.Size; y++)
            for (int x = 0; x < Tile.Size / 2; x++)
                baseTile.WritablePixels[y * Tile.Size + x] = Rgba.Pack(255, 255, 255, 255);
        uint red = Rgba.Pack(255, 0, 0, 255), green = Rgba.Premultiply(Rgba.Pack(0, 255, 0, 128));
        var dst = new uint[Tile.PixelCount];
        Compositor.CompositeTile(new CompositeLayer[]
        {
            new(baseTile.Memory, 1f, BlendMode.Normal),
            new(Solid(red), 1f, BlendMode.Normal, Clip: true),
            new(Solid(green), 1f, BlendMode.Normal, Clip: true),
        }, dst);

        Assert.Equal(0u, dst[Tile.Size - 1]);                  // right half: nothing
        Assert.Equal(Rgba.Pack(127, 128, 0, 255), dst[0]);      // left half: green(½) over red
    }
}
