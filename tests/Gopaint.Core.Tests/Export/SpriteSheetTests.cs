using System.Text.Json;
using Gopaint.Core.Export;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Tests.Export;

public class SpriteSheetTests
{
    private const int W = 40, H = 30;
    private static readonly uint Red = Rgba.Pack(220, 30, 40, 255), Blue = Rgba.Pack(30, 90, 230, 255);

    private static uint[] Square(int x0, int y0, int size, uint colour)
    {
        var px = new uint[W * H];
        for (int y = y0; y < y0 + size; y++) for (int x = x0; x < x0 + size; x++) px[y * W + x] = colour;
        return px;
    }

    /// <summary>
    /// 6 frames at 10 fps on one transparent layer: A (red, 5..14 × 5..14), B (blue, 20..29 × 10..19), B held,
    /// A again (a cycle: same cel), then blank held for two frames.
    /// </summary>
    private static Document Animation()
    {
        var doc = new DocumentBuilder(W, H, fps: 10, frameCount: 6).AddRasterLayer("Ink").Build();
        var ink = (RasterLayer)doc.Layers[0];
        ink.Track.ClearKeys();
        CelId Cel(uint[] pixels)
        {
            var grid = new SparseTileGrid();
            grid.WriteStraightPixels(0, 0, W, H, pixels);
            var cel = new RasterCel(doc.NewCelId(), grid);
            ink.Track.AddCel(cel);
            return cel.Id;
        }
        var a = Cel(Square(5, 5, 10, Red));
        var b = Cel(Square(20, 10, 10, Blue));
        ink.Track.SetKey(0, a);
        ink.Track.SetKey(1, b);
        ink.Track.SetKey(3, a);
        ink.Track.SetKey(4, null);
        return doc;
    }

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gopaint-sheet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static ExportOptions Options(SpriteSheetOptions sheet, bool transparent = true) =>
        new(ExportFormat.SpriteSheet, 0, 5, Transparent: transparent, Background: Rgba.Pack(255, 255, 255, 255), Sheet: sheet);

    private static (uint[] Pixels, int W, int H, JsonElement Json) Run(Document doc, ExportOptions options, string dir)
    {
        string path = Path.Combine(dir, "sheet.png");
        var files = Exporter.Export(doc, options, path);
        var (px, w, h, _) = Decoders.Png(File.ReadAllBytes(path));
        var json = options.SheetOrDefault.WriteJson
            ? JsonDocument.Parse(File.ReadAllText(SpriteSheet.JsonPath(path))).RootElement.Clone()
            : default;
        Assert.Equal(options.SheetOrDefault.WriteJson ? 2 : 1, files.Count);
        Assert.Equal(files.Count, Directory.GetFiles(dir).Length); // no .tmp left behind
        return (px, w, h, json);
    }

    private static uint[] Crop(uint[] px, int stride, PixelRect r)
    {
        var result = new uint[r.Width * r.Height];
        for (int y = 0; y < r.Height; y++) px.AsSpan((r.Y + y) * stride + r.X, r.Width).CopyTo(result.AsSpan(y * r.Width));
        return result;
    }

    private static PixelRect CellRect(JsonElement json, int index)
    {
        var c = json.GetProperty("cells")[index];
        return new PixelRect(c.GetProperty("x").GetInt32(), c.GetProperty("y").GetInt32(), c.GetProperty("w").GetInt32(), c.GetProperty("h").GetInt32());
    }

    // ---------------------------------------------------------------- layout

    [Theory]
    [InlineData(1, 10, 10, 1, 1)]
    [InlineData(4, 10, 10, 2, 2)]
    [InlineData(5, 10, 10, 3, 2)]
    [InlineData(9, 10, 10, 3, 3)]
    [InlineData(8, 40, 10, 2, 4)]  // wide cells: fewer columns keep the sheet square-ish (80 × 40 → 2 × 4 = 80 × 40)
    [InlineData(8, 10, 40, 6, 2)]  // tall cells: more columns
    public void Layout_Auto_IsNearSquare(int cells, int w, int h, int cols, int rows)
    {
        var l = SpriteSheet.Layout(cells, w, h, 0, 0);
        Assert.Equal((cols, rows), (l.Columns, l.Rows));
        Assert.True(l.Columns * l.Rows >= cells && (l.Rows - 1) * l.Columns < cells);
    }

    [Fact]
    public void Layout_FixedColumns_Strips_AndPadding()
    {
        var row = SpriteSheet.Layout(5, 10, 8, 99, 0);
        Assert.Equal((5, 1, 50, 8), (row.Columns, row.Rows, row.Width, row.Height));
        var column = SpriteSheet.Layout(5, 10, 8, 1, 0);
        Assert.Equal((1, 5, 10, 40), (column.Columns, column.Rows, column.Width, column.Height));

        var padded = SpriteSheet.Layout(5, 10, 8, 2, 3);
        Assert.Equal((2, 3), (padded.Columns, padded.Rows));
        Assert.Equal((3 + 2 * 13, 3 + 3 * 11), (padded.Width, padded.Height));
        Assert.Equal(new PixelRect(3, 3, 10, 8), padded.Cell(0));
        Assert.Equal(new PixelRect(16, 3, 10, 8), padded.Cell(1));
        Assert.Equal(new PixelRect(3, 14, 10, 8), padded.Cell(2));
        Assert.Equal(new PixelRect(3, 25, 10, 8), padded.Cell(4));
    }

    // ---------------------------------------------------------------- export

    [Fact]
    public void SkipHolds_OneCellPerDistinctPicture_CellsMatchRenderer_JsonTimesAddUp()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            var (px, w, h, json) = Run(doc, Options(new SpriteSheetOptions(Padding: 2)), dir);
            Assert.Equal(3, json.GetProperty("cells").GetArrayLength()); // A, B, blank (the cycle back to A reuses A)
            Assert.Equal((w, h), (json.GetProperty("size").GetProperty("w").GetInt32(), json.GetProperty("size").GetProperty("h").GetInt32()));
            Assert.Equal("sheet.png", json.GetProperty("image").GetString());
            Assert.Equal(10, json.GetProperty("fps").GetInt32());

            var frames = json.GetProperty("frames").EnumerateArray()
                .Select(f => (f.GetProperty("cell").GetInt32(), f.GetProperty("frames").GetInt32(), f.GetProperty("ms").GetInt32())).ToList();
            Assert.Equal(new[] { (0, 1, 100), (1, 2, 200), (0, 1, 100), (2, 2, 200) }, frames);

            var r = new FrameRenderer(doc, Options(new SpriteSheetOptions()));
            int[] firstFrameOfCell = { 0, 1, 4 };
            for (int c = 0; c < 3; c++)
            {
                var expected = r.Render(firstFrameOfCell[c], out _);
                Assert.Equal(expected, Crop(px, w, CellRect(json, c)));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WithoutSkipHolds_EveryFrameHasACell()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            var (px, w, _, json) = Run(doc, Options(new SpriteSheetOptions(Columns: 6, SkipHolds: false)), dir);
            Assert.Equal(6, json.GetProperty("cells").GetArrayLength());
            Assert.Equal((6, 1), (json.GetProperty("columns").GetInt32(), json.GetProperty("rows").GetInt32()));
            Assert.Equal(Enumerable.Range(0, 6), json.GetProperty("frames").EnumerateArray().Select(f => f.GetProperty("cell").GetInt32()));
            Assert.Equal(Crop(px, w, CellRect(json, 1)), Crop(px, w, CellRect(json, 2))); // the held frame, again
            Assert.Equal(Crop(px, w, CellRect(json, 0)), Crop(px, w, CellRect(json, 3))); // the cycle, again
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Trim_CropsToTheUnionOfVisiblePixels_OnlyWhenTransparent()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            var (px, w, _, json) = Run(doc, Options(new SpriteSheetOptions(Trim: true)), dir);
            Assert.Equal((5, 5), (json.GetProperty("offset").GetProperty("x").GetInt32(), json.GetProperty("offset").GetProperty("y").GetInt32()));
            var cell = CellRect(json, 0);
            Assert.Equal((25, 15), (cell.Width, cell.Height)); // x 5..29, y 5..19
            var full = new FrameRenderer(doc, Options(new SpriteSheetOptions())).Render(1, out _);
            Assert.Equal(Crop(full, W, new PixelRect(5, 5, 25, 15)), Crop(px, w, CellRect(json, 1)));
        }
        finally { Directory.Delete(dir, true); }

        dir = TempDir();
        try
        {
            var (px, w, h, json) = Run(doc, Options(new SpriteSheetOptions(Trim: true, Padding: 1), transparent: false), dir);
            Assert.Equal((W, H), (CellRect(json, 0).Width, CellRect(json, 0).Height)); // flattened: nothing to trim
            Assert.Equal(Rgba.Pack(255, 255, 255, 255), px[0]);                       // padding is the background
            Assert.All(px, p => Assert.Equal(255, Rgba.A(p)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void NoJson_WritesOnlyThePng()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            var (_, w, h, _) = Run(doc, Options(new SpriteSheetOptions(Columns: 3, WriteJson: false)), dir);
            Assert.Equal((3 * W, H), (w, h));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Cancelled_OrTooLarge_LeavesNothingBehind()
    {
        var doc = Animation();
        string dir = TempDir();
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                Exporter.Export(doc, Options(new SpriteSheetOptions()), Path.Combine(dir, "x.png"), null, cts.Token));
            // Nine distinct 2000 px wide frames in one row: 18000 px, over the 16384 limit.
            var big = new DocumentBuilder(2000, 10, fps: 10, frameCount: 9).AddRasterLayer("Ink").Build();
            var ink = (RasterLayer)big.Layers[0];
            ink.Track.ClearKeys();
            for (int f = 0; f < 9; f++)
            {
                var grid = new SparseTileGrid();
                var px = new uint[2000 * 10];
                px[f] = Red; // a distinct picture per frame
                grid.WriteStraightPixels(0, 0, 2000, 10, px);
                var cel = new RasterCel(big.NewCelId(), grid);
                ink.Track.AddCel(cel);
                ink.Track.SetKey(f, cel.Id);
            }
            var tooWide = new ExportOptions(ExportFormat.SpriteSheet, 0, 8, Transparent: true, Sheet: new SpriteSheetOptions(Columns: 9));
            Assert.Throws<InvalidOperationException>(() => Exporter.Export(big, tooWide, Path.Combine(dir, "y.png")));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }
}
