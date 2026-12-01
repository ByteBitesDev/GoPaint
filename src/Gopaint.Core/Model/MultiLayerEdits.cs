using Gopaint.Core.History;

namespace Gopaint.Core.Model;

/// <summary>
/// Edits of several layers at once (multi-selection), each returned as one <see cref="MacroCommand"/> that is
/// already applied — execute it through the history to record it. Null when nothing would change or the edit is
/// not possible; the document is then untouched.
/// <para>A selection can hold a group and layers inside it; edits that act on whole layers (move, delete, duplicate,
/// group) act on the outermost selected ones only (<see cref="Outermost"/>).</para>
/// </summary>
public static class MultiLayerEdits
{
    /// <summary>
    /// <paramref name="layers"/> that are in the document and not inside another of them, in stack order (bottom
    /// first, as in <see cref="Document.AllLayers"/>).
    /// </summary>
    public static List<Layer> Outermost(Document doc, IEnumerable<Layer> layers)
    {
        var set = layers.Where(doc.Contains).ToHashSet();
        return doc.AllLayers.Where(l => set.Contains(l) && !set.Any(o => o is GroupLayer g && l.IsInside(g))).ToList();
    }

    /// <summary>
    /// Reorders the top level to <paramref name="bottomFirst"/> (a permutation of <see cref="Document.Layers"/>) with
    /// the fewest obvious moves: for each position from the bottom, the layer that belongs there is moved in.
    /// </summary>
    public static MacroCommand? Reorder(Document doc, IReadOnlyList<Layer> bottomFirst, string name = "Move layers")
    {
        if (bottomFirst.Count != doc.Layers.Count || bottomFirst.Distinct().Count() != bottomFirst.Count
            || bottomFirst.Any(l => l.Parent is not null || doc.IndexOf(l) < 0))
            throw new ArgumentException("Not a permutation of the document's top-level layers.", nameof(bottomFirst));
        var macro = new MacroCommand(name);
        for (int i = 0; i < bottomFirst.Count; i++)
            if (!ReferenceEquals(doc.Layers[i], bottomFirst[i]))
                macro.Apply(new MoveLayerCommand(doc, bottomFirst[i], i));
        return macro.StepCount == 0 ? null : macro;
    }

    /// <summary>
    /// Moves <paramref name="layers"/> (their outermost ones, kept in stack order) as one block into
    /// <paramref name="parent"/> (null = top level) just below what is now at <paramref name="slot"/> of it
    /// (slot = its member count: on top). Null when nothing moves, or when that would put a group into itself.
    /// </summary>
    public static MacroCommand? MoveBlockTo(Document doc, IEnumerable<Layer> layers, GroupLayer? parent, int slot, string? name = null)
    {
        var block = Outermost(doc, layers);
        if (block.Count == 0 || (parent is not null && !doc.Contains(parent))) return null;
        if (block.Any(l => !doc.CanContain(parent, l))) return null;
        var siblings = doc.ChildrenOf(parent);
        if (slot < 0 || slot > siblings.Count) throw new ArgumentOutOfRangeException(nameof(slot));
        // Insert below a fixed marker: the first layer at or above the slot that isn't moving (null = on top).
        Layer? marker = null;
        for (int i = slot; i < siblings.Count && marker is null; i++)
            if (!block.Contains(siblings[i])) marker = siblings[i];
        // Already a contiguous run in order just below the marker: nothing would change.
        int end = marker is null ? siblings.Count : doc.IndexOf(marker);
        if (block.All(l => ReferenceEquals(l.Parent, parent))
            && block.Select((l, k) => doc.IndexOf(l) == end - block.Count + k).All(x => x)) return null;

        var macro = new MacroCommand(name ?? (block.Count == 1 ? "Move layer" : "Move layers"));
        foreach (var layer in block) // bottom first: each lands just below the marker, above the previous one
        {
            int at = marker is null ? doc.ChildrenOf(parent).Count : doc.IndexOf(marker);
            if (MoveLayerCommand.ToSlot(doc, layer, parent, at) is { } move) macro.Apply(move);
        }
        return macro.StepCount == 0 ? null : macro;
    }

    /// <summary>
    /// Moves <paramref name="layers"/> (kept in their stack order) as one block so it sits directly above
    /// (<paramref name="above"/> true) or below <paramref name="anchor"/>, in the anchor's group. The anchor must not
    /// be one of them or inside one of them.
    /// </summary>
    public static MacroCommand? MoveBlock(Document doc, IReadOnlyCollection<Layer> layers, Layer anchor, bool above)
    {
        if (layers.Count == 0 || doc.IndexOf(anchor) < 0 || layers.Contains(anchor)
            || layers.Any(l => l is GroupLayer g && anchor.IsInside(g))) return null;
        return MoveBlockTo(doc, layers, anchor.Parent, doc.IndexOf(anchor) + (above ? 1 : 0));
    }

    /// <summary>
    /// Puts <paramref name="layers"/> (their outermost ones, kept in stack order) into a new pass-through group that
    /// takes the place of the topmost of them. The new group is <paramref name="group"/>.
    /// </summary>
    public static MacroCommand? Group(Document doc, IEnumerable<Layer> layers, string name, out GroupLayer? group)
    {
        group = null;
        var block = Outermost(doc, layers);
        if (block.Count == 0) return null;
        var top = block[^1];
        var macro = new MacroCommand("Group layers");
        var add = AddLayerCommand.NewGroup(doc, top.Parent, doc.IndexOf(top) + 1, name);
        macro.Apply(add);
        group = (GroupLayer)add.Layer;
        if (MoveBlockTo(doc, block, group, 0) is { } move) macro.Apply(move);
        return macro;
    }

    /// <summary>Moves a group's members out into its place (same order) and removes the group.</summary>
    public static MacroCommand? Ungroup(Document doc, GroupLayer group)
    {
        if (doc.IndexOf(group) < 0) return null;
        var macro = new MacroCommand("Ungroup");
        if (MoveBlockTo(doc, group.Children.ToList(), group.Parent, doc.IndexOf(group)) is { } move) macro.Apply(move);
        macro.Apply(new RemoveLayerCommand(doc, group));
        return macro;
    }

    /// <summary>
    /// Merges <paramref name="layers"/> (two or more, all in the same group) into the lowest of them, as successive
    /// merge-downs from the bottom up — the same as flattening them on their own. Layers in between that aren't
    /// selected end up above the result. Returns null with the blocking reason when any merge-down isn't possible
    /// (see <see cref="MergeDownCommand.Check"/>).
    /// </summary>
    public static MacroCommand? Merge(Document doc, IReadOnlyCollection<RasterLayer> layers, out MergeDownBlocker blocker)
    {
        blocker = MergeDownBlocker.None;
        var ordered = layers.Distinct().OrderBy(doc.IndexOf).ToList();
        if (ordered.Count < 2 || ordered.Any(l => doc.IndexOf(l) < 0)) { blocker = MergeDownBlocker.NotInDocument; return null; }
        if (ordered.Any(l => !ReferenceEquals(l.Parent, ordered[0].Parent))) { blocker = MergeDownBlocker.DifferentGroups; return null; }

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

    /// <summary>Deletes <paramref name="layers"/> (a group with everything in it); refused (null) when that would leave the document without layers.</summary>
    public static MacroCommand? Delete(Document doc, IReadOnlyCollection<Layer> layers)
    {
        var victims = Outermost(doc, layers);
        if (victims.Count == 0 || doc.Layers.All(victims.Contains)) return null;
        var macro = new MacroCommand(victims.Count == 1 ? RemoveName(victims[0]) : "Delete layers");
        foreach (var l in victims) macro.Apply(new RemoveLayerCommand(doc, l));
        return macro;

        static string RemoveName(Layer l) => l is GroupLayer ? "Delete group" : "Delete layer";
    }

    /// <summary>
    /// Duplicates each of <paramref name="layers"/> (their outermost ones; a group with everything in it) directly
    /// above itself. The copies, in stack order, are in <paramref name="copies"/>.
    /// </summary>
    public static MacroCommand? Duplicate(Document doc, IReadOnlyCollection<Layer> layers, out List<Layer> copies)
    {
        copies = new List<Layer>();
        var sources = Outermost(doc, layers);
        if (sources.Count == 0) return null;
        var macro = new MacroCommand(sources.Count == 1 ? (sources[0] is GroupLayer ? "Duplicate group" : "Duplicate layer") : "Duplicate layers");
        foreach (var l in sources)
        {
            var add = AddLayerCommand.Duplicate(doc, l);
            macro.Apply(add);
            copies.Add(add.Layer);
        }
        return macro;
    }

    /// <summary>Applies <paramref name="change"/> to each layer's properties; null if no layer changes.</summary>
    public static MacroCommand? SetProperties(Document doc, IReadOnlyCollection<Layer> layers, Func<LayerProperties, LayerProperties> change, string name)
    {
        var macro = new MacroCommand(name);
        foreach (var l in layers.Distinct())
        {
            var after = l.Sanitize(change(l.Properties));
            if (after != l.Properties) macro.Apply(new SetLayerPropertiesCommand(doc, l, after));
        }
        return macro.StepCount == 0 ? null : macro;
    }
}
