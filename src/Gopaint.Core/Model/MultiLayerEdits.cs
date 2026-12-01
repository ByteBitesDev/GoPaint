using Gopaint.Core.History;

namespace Gopaint.Core.Model;

/// <summary>
/// Edits of several layers at once (multi-selection), each returned as one <see cref="MacroCommand"/> that is
/// already applied — execute it through the history to record it. Null when nothing would change or the edit is
/// not possible; the document is then untouched.
/// </summary>
public static class MultiLayerEdits
{
    /// <summary>
    /// Reorders the stack to <paramref name="bottomFirst"/> (a permutation of the document's layers) with the fewest
    /// obvious moves: for each position from the bottom, the layer that belongs there is moved in.
    /// </summary>
    public static MacroCommand? Reorder(Document doc, IReadOnlyList<Layer> bottomFirst, string name = "Move layers")
    {
        if (bottomFirst.Count != doc.Layers.Count || bottomFirst.Distinct().Count() != bottomFirst.Count
            || bottomFirst.Any(l => doc.IndexOf(l) < 0))
            throw new ArgumentException("Not a permutation of the document's layers.", nameof(bottomFirst));
        var macro = new MacroCommand(name);
        for (int i = 0; i < bottomFirst.Count; i++)
            if (!ReferenceEquals(doc.Layers[i], bottomFirst[i]))
                macro.Apply(new MoveLayerCommand(doc, bottomFirst[i], i));
        return macro.StepCount == 0 ? null : macro;
    }

    /// <summary>
    /// Moves <paramref name="layers"/> (kept in their stack order) as one block so it sits directly above
    /// (<paramref name="above"/> true) or below <paramref name="anchor"/>. The anchor must not be one of them.
    /// </summary>
    public static MacroCommand? MoveBlock(Document doc, IReadOnlyCollection<Layer> layers, Layer anchor, bool above)
    {
        if (layers.Count == 0 || layers.Contains(anchor)) return null;
        var block = doc.Layers.Where(layers.Contains).ToList();
        var rest = doc.Layers.Where(l => !layers.Contains(l)).ToList();
        int at = rest.IndexOf(anchor) + (above ? 1 : 0);
        rest.InsertRange(at, block);
        return Reorder(doc, rest, block.Count == 1 ? "Move layer" : "Move layers");
    }

    /// <summary>
    /// Merges <paramref name="layers"/> (two or more) into the lowest of them, as successive merge-downs from the
    /// bottom up — the same as flattening them on their own. Layers in between that aren't selected end up above
    /// the result. Returns null with the blocking reason when any merge-down isn't possible (see
    /// <see cref="MergeDownCommand.Check"/>).
    /// </summary>
    public static MacroCommand? Merge(Document doc, IReadOnlyCollection<RasterLayer> layers, out MergeDownBlocker blocker)
    {
        blocker = MergeDownBlocker.None;
        var ordered = layers.Distinct().OrderBy(doc.IndexOf).ToList();
        if (ordered.Count < 2 || ordered.Any(l => doc.IndexOf(l) < 0)) { blocker = MergeDownBlocker.NotInDocument; return null; }

        var macro = new MacroCommand("Merge layers");
        var target = ordered[0];
        foreach (var layer in ordered.Skip(1))
        {
            int want = doc.IndexOf(target) + 1;
            if (doc.IndexOf(layer) != want) macro.Apply(new MoveLayerCommand(doc, layer, want));
            blocker = MergeDownCommand.Check(doc, layer);
            if (blocker != MergeDownBlocker.None)
            {
                macro.Abort();
                return null;
            }
            macro.Apply(new MergeDownCommand(doc, layer));
        }
        return macro;
    }

    /// <summary>Deletes <paramref name="layers"/>; refused (null) when that would leave the document without layers.</summary>
    public static MacroCommand? Delete(Document doc, IReadOnlyCollection<Layer> layers)
    {
        var victims = layers.Distinct().Where(l => doc.IndexOf(l) >= 0).ToList();
        if (victims.Count == 0 || victims.Count >= doc.Layers.Count) return null;
        var macro = new MacroCommand(victims.Count == 1 ? "Delete layer" : "Delete layers");
        foreach (var l in victims) macro.Apply(new RemoveLayerCommand(doc, l));
        return macro;
    }

    /// <summary>Duplicates each of <paramref name="layers"/> directly above itself. The copies, bottom first, are in <paramref name="copies"/>.</summary>
    public static MacroCommand? Duplicate(Document doc, IReadOnlyCollection<RasterLayer> layers, out List<RasterLayer> copies)
    {
        copies = new List<RasterLayer>();
        var sources = layers.Distinct().Where(l => doc.IndexOf(l) >= 0).OrderBy(doc.IndexOf).ToList();
        if (sources.Count == 0) return null;
        var macro = new MacroCommand(sources.Count == 1 ? "Duplicate layer" : "Duplicate layers");
        foreach (var l in sources)
        {
            var add = AddLayerCommand.Duplicate(doc, l);
            macro.Apply(add);
            copies.Add((RasterLayer)add.Layer);
        }
        return macro;
    }

    /// <summary>Applies <paramref name="change"/> to each layer's properties; null if no layer changes.</summary>
    public static MacroCommand? SetProperties(Document doc, IReadOnlyCollection<Layer> layers, Func<LayerProperties, LayerProperties> change, string name)
    {
        var macro = new MacroCommand(name);
        foreach (var l in layers.Distinct())
        {
            var after = change(l.Properties);
            if (after != l.Properties) macro.Apply(new SetLayerPropertiesCommand(doc, l, after));
        }
        return macro.StepCount == 0 ? null : macro;
    }
}
