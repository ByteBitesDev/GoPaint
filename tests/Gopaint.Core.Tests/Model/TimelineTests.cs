using Gopaint.Core.History;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;
using Gopaint.Core.Painting;

namespace Gopaint.Core.Tests.Model;

public class TimelineTests
{
    private static readonly BrushSettings Brush = new() { Diameter = 20, Hardness = 1, Color = Rgba.Pack(255, 0, 0, 255) };

    /// <summary>One layer "Ink" with keys built from (frame, celName) pairs; celName null = blank key.</summary>
    private static (Document Doc, RasterLayer Layer, Dictionary<string, RasterCel> Cels) Doc(int frameCount,
        params (int Frame, string? Cel)[] keys)
    {
        var doc = new DocumentBuilder(600, 300, frameCount: frameCount).AddRasterLayer("Ink").Build();
        var layer = (RasterLayer)doc.Layers[0];
        layer.Track.ClearKeys();
        foreach (var id in layer.Track.Library.Keys.ToArray()) layer.Track.RemoveCel(id);
        var cels = new Dictionary<string, RasterCel>();
        foreach (var (frame, name) in keys)
        {
            CelId? id = null;
            if (name is not null)
            {
                if (!cels.TryGetValue(name, out var cel))
                {
                    cel = new RasterCel(doc.NewCelId(), new SparseTileGrid());
                    layer.Track.AddCel(cel);
                    cels[name] = cel;
                }
                id = cel.Id;
            }
            layer.Track.SetKey(frame, id);
        }
        return (doc, layer, cels);
    }

    /// <summary>Keys as "frame:cel" with cel names, "-" for blank, e.g. "0:a 3:- 5:b".</summary>
    private static string Describe(RasterLayer layer, Dictionary<string, RasterCel> cels, Dictionary<CelId, string>? extra = null)
    {
        var names = cels.ToDictionary(kv => kv.Value.Id, kv => kv.Key);
        if (extra is not null) foreach (var (k, v) in extra) names[k] = v;
        return string.Join(" ", layer.Track.Keys.Select(k => $"{k.Key}:{(k.Value is { } id ? names.GetValueOrDefault(id, "new") : "-")}"));
    }

    private static StrokeCommand? Draw(Document doc, RasterLayer layer, int frame, params (float X, float Y)[] points)
    {
        var s = new StrokeSession(doc, layer, frame, Brush, StrokeMode.Paint);
        foreach (var (x, y) in points) s.Add(new StrokeSample(x, y, 1f));
        return s.End();
    }

    // ---------------------------------------------------------------- new / duplicate drawing

    [Fact]
    public void NewDrawing_OnHeldFrame_KeysThatFrame()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (6, "b"));
        var cmd = TrackEditCommand.NewDrawing(doc, layer, 3, duplicate: false)!;
        new CommandHistory().Execute(cmd);
        Assert.Equal(3, cmd.TargetFrame);
        Assert.Equal("0:a 3:new 6:b", Describe(layer, cels));
        Assert.Equal(0, cmd.NewCel!.Grid.TileCount);
    }

    [Fact]
    public void NewDrawing_OnKeyFrame_GoesToNextFrame_AndShiftsOnlyWhenNeeded()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (3, "b"));
        var history = new CommandHistory();

        var held = TrackEditCommand.NewDrawing(doc, layer, 0, false)!; // frame 1 is a hold of a: no shift
        history.Execute(held);
        Assert.Equal(1, held.TargetFrame);
        Assert.Equal("0:a 1:new 3:b", Describe(layer, cels));
        history.Undo();

        var (doc2, layer2, cels2) = Doc(12, (0, "a"), (1, "b"), (2, "c"));
        var shift = TrackEditCommand.NewDrawing(doc2, layer2, 0, false)!; // frame 1 is a key: later keys move right
        new CommandHistory().Execute(shift);
        Assert.Equal("0:a 1:new 2:b 3:c", Describe(layer2, cels2));
    }

    [Fact]
    public void NewDrawing_ReplacesBlankKey_AndNeverReplacesADrawing()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (4, null));
        new CommandHistory().Execute(TrackEditCommand.NewDrawing(doc, layer, 4, false)!);
        Assert.Equal("0:a 4:new", Describe(layer, cels));
        Assert.Contains(cels["a"].Id, layer.Track.Library.Keys);
    }

    [Fact]
    public void Duplicate_SharesTiles_AndIsIndependentAfterPainting()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"));
        var history = new CommandHistory();
        history.Execute(Draw(doc, layer, 0, (20, 20), (300, 20))!);
        int tiles = cels["a"].Grid.TileCount;

        var dup = TrackEditCommand.NewDrawing(doc, layer, 0, duplicate: true)!;
        history.Execute(dup);
        Assert.Equal("0:a 1:new", Describe(layer, cels));
        Assert.Equal(0, dup.MemoryBytes);
        foreach (var c in cels["a"].Grid.Coords) Assert.Same(cels["a"].Grid.GetTile(c), dup.NewCel!.Grid.GetTile(c));

        history.Execute(Draw(doc, layer, 1, (20, 280), (300, 280))!); // tile row 1: new tiles
        Assert.Equal(tiles, cels["a"].Grid.TileCount);
        Assert.True(dup.NewCel!.Grid.TileCount > tiles);
    }

    [Fact]
    public void Duplicate_OfBlankFrame_IsUnavailable()
    {
        var (doc, layer, _) = Doc(12, (2, "a"));
        Assert.Null(TrackEditCommand.NewDrawing(doc, layer, 0, duplicate: true));
    }

    [Fact]
    public void NewDrawing_PastTheEnd_ExtendsLength_UndoRestores()
    {
        var (doc, layer, _) = Doc(4, (0, "a"), (3, "b"));
        var history = new CommandHistory();
        int timelineEvents = 0;
        doc.TimelineChanged += _ => timelineEvents++;
        history.Execute(TrackEditCommand.NewDrawing(doc, layer, 3, false)!);
        Assert.Equal(5, doc.FrameCount);
        Assert.True(timelineEvents >= 2); // the layer's keys and the length
        history.Undo();
        Assert.Equal(4, doc.FrameCount);
    }

    // ---------------------------------------------------------------- remove key / insert / delete frame

    [Fact]
    public void RemoveKey_RetiresUnusedCel_UndoRestoresIt()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (3, "b"), (6, "a"));
        var history = new CommandHistory();
        Assert.Null(TrackEditCommand.RemoveKey(doc, layer, 4));

        history.Execute(TrackEditCommand.RemoveKey(doc, layer, 3)!);
        Assert.Equal("0:a 6:a", Describe(layer, cels));
        Assert.DoesNotContain(cels["b"].Id, layer.Track.Library.Keys);
        Assert.Same(cels["a"], layer.Track.CelAt(4));

        history.Execute(TrackEditCommand.RemoveKey(doc, layer, 6)!); // a is still keyed at 0: stays
        Assert.Contains(cels["a"].Id, layer.Track.Library.Keys);

        history.Undo();
        history.Undo();
        Assert.Equal("0:a 3:b 6:a", Describe(layer, cels));
        Assert.Same(cels["b"], layer.Track.Library[cels["b"].Id]);
    }

    [Fact]
    public void InsertFrame_LengthensHeldExposure_OnThisLayerOnly()
    {
        var doc = new DocumentBuilder(300, 200, frameCount: 12).AddRasterLayer("A").AddRasterLayer("B").Build();
        var a = (RasterLayer)doc.Layers[0];
        var b = (RasterLayer)doc.Layers[1];
        var history = new CommandHistory();
        history.Execute(TrackEditCommand.NewDrawing(doc, a, 4, false)!);
        history.Execute(TrackEditCommand.NewDrawing(doc, b, 4, false)!);

        history.Execute(TrackEditCommand.InsertFrame(doc, a, 1)!); // inside the hold of frame 0
        Assert.Equal(new[] { 0, 5 }, a.Track.KeyFrames);
        Assert.Equal(new[] { 0, 4 }, b.Track.KeyFrames);

        Assert.Null(TrackEditCommand.InsertFrame(doc, a, 7)); // last exposure already holds to the end
    }

    [Fact]
    public void DeleteFrame_ShortensHold_AndDropsOneFrameExposure()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (3, "b"), (4, "c"));
        var history = new CommandHistory();

        history.Execute(TrackEditCommand.DeleteFrame(doc, layer, 1)!); // shortens a's hold
        Assert.Equal("0:a 2:b 3:c", Describe(layer, cels));

        history.Execute(TrackEditCommand.DeleteFrame(doc, layer, 2)!); // b shows for one frame: it goes
        Assert.Equal("0:a 2:c", Describe(layer, cels));
        Assert.DoesNotContain(cels["b"].Id, layer.Track.Library.Keys);

        history.Execute(TrackEditCommand.DeleteFrame(doc, layer, 0)!); // a's key survives: its hold continues
        Assert.Equal("0:a 1:c", Describe(layer, cels));

        Assert.Null(TrackEditCommand.DeleteFrame(doc, layer, 5)); // inside the final hold: nothing moves

        history.Undo(); history.Undo(); history.Undo();
        Assert.Equal("0:a 3:b 4:c", Describe(layer, cels));
    }

    // ---------------------------------------------------------------- stroke on a blank frame

    [Fact]
    public void StrokeOnBlankFrame_CreatesDrawingThere_OneUndoStep()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (2, null));
        var history = new CommandHistory();
        Assert.Null(TrackEditCommand.DrawingForStroke(doc, layer, 1)); // a is shown there

        var key = TrackEditCommand.DrawingForStroke(doc, layer, 5)!;
        history.Execute(key);
        var stroke = Draw(doc, layer, 5, (20, 20), (300, 20))!;
        history.Execute(stroke, mergeWithPrevious: true);

        Assert.Equal(1, history.UndoCount);
        Assert.Equal("Brush stroke", history.NextUndoName);
        Assert.Equal("0:a 2:- 5:new", Describe(layer, cels));
        Assert.Null(layer.Track.CelAt(4));
        Assert.True(layer.Track.CelAt(5)!.Grid.TileCount > 0);
        Assert.Equal(stroke.MemoryBytes, key.MemoryBytes);

        history.Undo();
        Assert.Equal("0:a 2:-", Describe(layer, cels));
        Assert.Equal(0, key.NewCel!.Grid.TileCount);
        history.Redo();
        Assert.True(layer.Track.CelAt(7)!.Grid.TileCount > 0);
    }

    [Fact]
    public void Rollback_ForgetsTheStep()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (2, null));
        var history = new CommandHistory();
        history.Execute(TrackEditCommand.DrawingForStroke(doc, layer, 3)!);
        Assert.True(history.Rollback());
        Assert.Equal("0:a 2:-", Describe(layer, cels));
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);
    }

    // ---------------------------------------------------------------- auto-key

    [Fact]
    public void AutoKeyOff_HeldFrame_EditsTheHeldDrawing()
    {
        var (doc, layer, _) = Doc(12, (0, "a"), (5, "b"));
        Assert.Null(TrackEditCommand.DrawingForStroke(doc, layer, 3));
        Assert.Null(TrackEditCommand.DrawingForStroke(doc, layer, 3, AutoKeyMode.Off));
    }

    [Theory]
    [InlineData(AutoKeyMode.Blank)]
    [InlineData(AutoKeyMode.Duplicate)]
    public void AutoKey_OwnKeyFrame_EditsThatDrawing(AutoKeyMode mode)
    {
        var (doc, layer, _) = Doc(12, (0, "a"), (5, "b"));
        Assert.Null(TrackEditCommand.DrawingForStroke(doc, layer, 0, mode));
        Assert.Null(TrackEditCommand.DrawingForStroke(doc, layer, 5, mode));
    }

    [Theory]
    [InlineData(AutoKeyMode.Off)]
    [InlineData(AutoKeyMode.Blank)]
    [InlineData(AutoKeyMode.Duplicate)]
    public void AutoKey_BlankFrame_AlwaysNewEmptyDrawing(AutoKeyMode mode)
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (2, null));
        var key = TrackEditCommand.DrawingForStroke(doc, layer, 4, mode)!;
        Assert.Equal("New drawing", key.Name);
        new CommandHistory().Execute(key);
        Assert.Equal("0:a 2:- 4:new", Describe(layer, cels));
        Assert.Equal(0, key.NewCel!.Grid.TileCount);
    }

    [Fact]
    public void AutoKeyBlank_HeldFrame_KeysEmptyDrawing_OneUndoStep()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (5, "b"));
        var history = new CommandHistory();
        history.Execute(Draw(doc, layer, 0, (20, 20), (300, 20))!);
        var aTiles = cels["a"].Grid.Coords.Select(c => cels["a"].Grid.GetTile(c)).ToArray();

        var key = TrackEditCommand.DrawingForStroke(doc, layer, 3, AutoKeyMode.Blank)!;
        history.Execute(key);
        Assert.Equal(0, key.NewCel!.Grid.TileCount);
        history.Execute(Draw(doc, layer, 3, (20, 280), (300, 280))!, mergeWithPrevious: true);

        Assert.Equal(2, history.UndoCount);
        Assert.Equal("0:a 3:new 5:b", Describe(layer, cels));
        Assert.Same(cels["a"], layer.Track.CelAt(2));
        Assert.Same(key.NewCel, layer.Track.CelAt(4));
        Assert.Equal(aTiles, cels["a"].Grid.Coords.Select(c => cels["a"].Grid.GetTile(c)).ToArray());
        Assert.True(key.NewCel.Grid.TileCount > 0);

        history.Undo();
        Assert.Equal("0:a 5:b", Describe(layer, cels));
        Assert.Equal(1, history.UndoCount);
    }

    [Fact]
    public void AutoKeyDuplicate_HeldFrame_CopiesHeldDrawing()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (5, "b"));
        var history = new CommandHistory();
        history.Execute(Draw(doc, layer, 0, (20, 20), (300, 20))!);
        var a = cels["a"];
        int aTileCount = a.Grid.TileCount;

        var key = TrackEditCommand.DrawingForStroke(doc, layer, 3, AutoKeyMode.Duplicate)!;
        Assert.Equal("Duplicate drawing", key.Name);
        history.Execute(key);
        Assert.Equal(0, key.MemoryBytes);
        foreach (var c in a.Grid.Coords) Assert.Same(a.Grid.GetTile(c), key.NewCel!.Grid.GetTile(c));

        history.Execute(Draw(doc, layer, 3, (20, 280), (300, 280))!, mergeWithPrevious: true);
        Assert.Equal(2, history.UndoCount);
        Assert.Equal("Brush stroke", history.NextUndoName);
        Assert.Equal("0:a 3:new 5:b", Describe(layer, cels));
        Assert.Equal(aTileCount, a.Grid.TileCount);
        Assert.True(key.NewCel!.Grid.TileCount > aTileCount);

        history.Undo();
        Assert.Equal("0:a 5:b", Describe(layer, cels));
        history.Redo();
        Assert.Equal("0:a 3:new 5:b", Describe(layer, cels));
        Assert.True(layer.Track.CelAt(4)!.Grid.TileCount > aTileCount);
    }

    [Fact]
    public void AutoKey_Rollback_LeavesKeysAsTheyWere()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (5, "b"));
        var history = new CommandHistory();
        history.Execute(TrackEditCommand.DrawingForStroke(doc, layer, 3, AutoKeyMode.Duplicate)!);
        Assert.True(history.Rollback());
        Assert.Equal("0:a 5:b", Describe(layer, cels));
        Assert.False(history.CanUndo);
    }

    // ---------------------------------------------------------------- timing

    [Fact]
    public void SetTiming_MergesConsecutiveEdits()
    {
        var doc = new DocumentBuilder(100, 100, fps: 24, frameCount: 10).AddRasterLayer("A").Build();
        var history = new CommandHistory();
        history.Execute(new SetTimingCommand(doc, 12, 10));
        history.Execute(new SetTimingCommand(doc, 8, 20), mergeWithPrevious: true);
        Assert.Equal((8, 20), (doc.Fps, doc.FrameCount));
        history.Undo();
        Assert.Equal((24, 10), (doc.Fps, doc.FrameCount));
    }

    // ---------------------------------------------------------------- onion skin

    [Fact]
    public void Onion_StepsByDrawing_SkippingHoldsBlanksAndRepeats()
    {
        var (_, layer, cels) = Doc(30, (0, "a"), (2, "b"), (5, null), (6, "c"), (8, "d"), (10, "b"), (12, "e"), (14, "f"));
        var onion = OnionSkin.Neighbours(layer.Track, 9, back: 3, forward: 3, frameCount: 14);

        string Name(OnionCel o) => cels.First(kv => kv.Value == o.Cel).Key;
        Assert.Equal(new[] { "c:-1", "b:-2", "a:-3", "e:1" }, onion.Select(o => $"{Name(o)}:{o.Step}"));
        // b at frame 10 repeats b at frame 2 (a cycle) → shown once; f is past the end.
    }

    [Fact]
    public void Onion_OnBlankFrame_ShowsBothSides()
    {
        var (_, layer, cels) = Doc(30, (0, "a"), (3, null), (6, "b"));
        var onion = OnionSkin.Neighbours(layer.Track, 4, 2, 2, 30);
        Assert.Equal(new[] { cels["a"], cels["b"] }, onion.Select(o => o.Cel));
    }

    // ---------------------------------------------------------------- exposure diff

    [Fact]
    public void ExposureDiff_IsEmptyAcrossHold_AndCoversBothDrawingsOnChange()
    {
        var (doc, layer, cels) = Doc(12, (0, "a"), (4, "b"));
        var history = new CommandHistory();
        history.Execute(Draw(doc, layer, 0, (20, 20), (40, 20))!);   // a: tile (0,0)
        history.Execute(Draw(doc, layer, 4, (540, 280), (570, 280))!); // b: tile (2,1)

        var f0 = ExposureSnapshot.Capture(doc, 0);
        Assert.Empty(f0.ChangedTiles(ExposureSnapshot.Capture(doc, 3))!);
        var changed = f0.ChangedTiles(ExposureSnapshot.Capture(doc, 4))!;
        Assert.Equal(new HashSet<TileCoord> { new(0, 0), new(2, 1) }, changed);

        history.Execute(AddLayerCommand.NewRaster(doc, 1, "B"));
        Assert.Null(f0.ChangedTiles(ExposureSnapshot.Capture(doc, 0))); // stack changed
    }
}
