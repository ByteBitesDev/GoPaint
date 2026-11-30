using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Tests.Model;

public class TrackTests
{
    private static RasterCel NewCel(int id) => new(new CelId(id), new SparseTileGrid());

    [Fact]
    public void EmptyTrack_ShowsNothing() => Assert.Null(new Track<RasterCel>().CelAt(0));

    [Fact]
    public void Key_HoldsUntilNextKey()
    {
        var t = new Track<RasterCel>();
        var a = NewCel(1); var b = NewCel(2);
        t.AddCel(a); t.AddCel(b);
        t.SetKey(2, a.Id);
        t.SetKey(6, b.Id);

        Assert.Null(t.CelAt(0));
        Assert.Null(t.CelAt(1));
        Assert.Same(a, t.CelAt(2));
        Assert.Same(a, t.CelAt(5));
        Assert.Same(b, t.CelAt(6));
        Assert.Same(b, t.CelAt(1000));
        Assert.Equal(2, t.KeyFrameAt(5));
    }

    [Fact]
    public void BlankKey_EndsExposure()
    {
        var t = new Track<RasterCel>();
        var a = NewCel(1);
        t.AddCel(a);
        t.SetKey(0, a.Id);
        t.SetKey(3, null);

        Assert.Same(a, t.CelAt(2));
        Assert.Null(t.CelAt(3));
        Assert.Equal(3, t.KeyFrameAt(4));
    }

    [Fact]
    public void Cycle_ReusesCelWithoutDuplicating()
    {
        var t = new Track<RasterCel>();
        var a = NewCel(1); var b = NewCel(2);
        t.AddCel(a); t.AddCel(b);
        for (int f = 0; f < 8; f += 2) t.SetKey(f, (f / 2) % 2 == 0 ? a.Id : b.Id);

        Assert.Equal(2, t.Library.Count);
        Assert.Same(a, t.CelAt(4));
        Assert.Same(b, t.CelAt(7));
    }

    [Fact]
    public void SetKey_RejectsCelNotInLibrary() =>
        Assert.Throws<InvalidOperationException>(() => new Track<RasterCel>().SetKey(0, new CelId(99)));
}
