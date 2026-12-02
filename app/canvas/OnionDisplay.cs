using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Canvas;

/// <summary>
/// Draws onion-skin drawings above the composite: one RenderingServer canvas item per drawing, with a tint
/// shader (red = earlier, green = later, fading with distance). The textures are the cels' own tiles — no
/// compositing — cached by tile reference. Tiles are immutable once frozen, so a cached texture can never go
/// stale; a stroke or undo swaps in new tile objects, which simply get new textures. Unused textures are freed
/// on every <see cref="Show"/>.
/// <para>
/// The onion sits under the current drawing: each onion tile is drawn through a <c>CanvasTexture</c> whose normal
/// channel is the current drawing's tile at the same spot (a transparent pixel where it has none), and the shader
/// hides the onion where that tile has alpha. A tile the current drawing shares with the onion drawing (an untouched
/// part of a duplicate) is skipped outright.
/// </para>
/// </summary>
public sealed class OnionDisplay : IDisposable
{
    private static readonly Vector3 PastTint = new(1.0f, 0.18f, 0.18f);
    private static readonly Vector3 FutureTint = new(0.1f, 0.75f, 0.25f);

    private sealed class Slot
    {
        public Slot(Rid item, ShaderMaterial material) { Item = item; Material = material; }
        public Rid Item { get; }
        public ShaderMaterial Material { get; }
    }

    private readonly Rid _parent;
    private readonly Shader _shader;
    private readonly List<Slot> _slots = new();
    private readonly Dictionary<Tile, Rid> _textures = new(ReferenceEqualityComparer.Instance);
    /// <summary>(onion tile, current drawing's tile or null) → CanvasTexture pairing their textures.</summary>
    private readonly Dictionary<(Tile Onion, Tile? Cover), Rid> _pairs = new(PairComparer.Instance);
    private Rid _transparent;
    private readonly byte[] _bytes = new byte[Tile.PixelCount * 4];
    private RenderingServer.CanvasItemTextureFilter _filter = RenderingServer.CanvasItemTextureFilter.Linear;

    public OnionDisplay(Rid parentCanvasItem)
    {
        _parent = parentCanvasItem;
        _shader = GD.Load<Shader>("res://app/canvas/onion.gdshader");
    }

    public RenderingServer.CanvasItemTextureFilter Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            foreach (var s in _slots) RenderingServer.CanvasItemSetDefaultTextureFilter(s.Item, value);
        }
    }

    /// <summary>
    /// Shows exactly <paramref name="cels"/> (pass an empty list to hide the onion skin), under
    /// <paramref name="current"/> — the active layer's drawing on this frame, if any.
    /// </summary>
    public void Show(Document doc, IReadOnlyList<OnionCel> cels, RasterCel? current)
    {
        long t0 = Dev.DevStats.Start();
        while (_slots.Count < cels.Count) _slots.Add(NewSlot());

        // Farther drawings first so nearer ones sit on top of them.
        var order = new List<OnionCel>(cels);
        order.Sort((a, b) => Math.Abs(b.Step).CompareTo(Math.Abs(a.Step)));

        var used = new HashSet<Tile>(ReferenceEqualityComparer.Instance);
        var usedPairs = new HashSet<(Tile, Tile?)>(PairComparer.Instance);
        for (int i = 0; i < _slots.Count; i++)
        {
            var slot = _slots[i];
            RenderingServer.CanvasItemClear(slot.Item);
            if (i >= order.Count) continue;

            var onion = order[i];
            int distance = Math.Abs(onion.Step);
            slot.Material.SetShaderParameter("tint", onion.Step < 0 ? PastTint : FutureTint);
            slot.Material.SetShaderParameter("opacity", 0.5f / distance);
            foreach (var coord in onion.Cel.Grid.Coords)
            {
                var visible = coord.PixelBounds.Intersect(doc.Bounds);
                if (visible.IsEmpty || onion.Cel.Grid.GetTile(coord) is not { } tile) continue;
                var cover = current?.Grid.GetTile(coord);
                if (ReferenceEquals(tile, cover)) continue; // same pixels: fully under the current drawing
                used.Add(tile);
                if (cover is not null) used.Add(cover);
                usedPairs.Add((tile, cover));
                var dest = new Rect2(visible.X, visible.Y, visible.Width, visible.Height);
                var src = new Rect2(visible.X - coord.X * Tile.Size, visible.Y - coord.Y * Tile.Size, visible.Width, visible.Height);
                RenderingServer.CanvasItemAddTextureRectRegion(slot.Item, dest, PairFor(tile, cover), src);
            }
        }

        var stalePairs = new List<(Tile, Tile?)>();
        foreach (var pair in _pairs.Keys) if (!usedPairs.Contains(pair)) stalePairs.Add(pair);
        foreach (var pair in stalePairs)
        {
            RenderingServer.FreeRid(_pairs[pair]);
            _pairs.Remove(pair);
        }

        var stale = new List<Tile>();
        foreach (var tile in _textures.Keys) if (!used.Contains(tile)) stale.Add(tile);
        foreach (var tile in stale)
        {
            RenderingServer.FreeRid(_textures[tile]);
            _textures.Remove(tile);
        }
        Dev.DevStats.Stop("onion.show", t0);
    }

    private Slot NewSlot()
    {
        var item = RenderingServer.CanvasItemCreate();
        RenderingServer.CanvasItemSetParent(item, _parent);
        RenderingServer.CanvasItemSetDrawIndex(item, _slots.Count); // slots overlap: order must be explicit
        RenderingServer.CanvasItemSetDefaultTextureFilter(item, _filter);
        var material = new ShaderMaterial { Shader = _shader };
        RenderingServer.CanvasItemSetMaterial(item, material.GetRid());
        return new Slot(item, material);
    }

    private Rid PairFor(Tile tile, Tile? cover)
    {
        if (_pairs.TryGetValue((tile, cover), out var rid)) return rid;
        rid = RenderingServer.CanvasTextureCreate();
        RenderingServer.CanvasTextureSetChannel(rid, RenderingServer.CanvasTextureChannel.Diffuse, TextureFor(tile));
        RenderingServer.CanvasTextureSetChannel(rid, RenderingServer.CanvasTextureChannel.Normal, cover is null ? Transparent() : TextureFor(cover));
        _pairs[(tile, cover)] = rid;
        return rid;
    }

    private Rid Transparent()
    {
        if (!_transparent.IsValid)
            _transparent = RenderingServer.Texture2DCreate(Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[4]));
        return _transparent;
    }

    private Rid TextureFor(Tile tile)
    {
        if (_textures.TryGetValue(tile, out var rid)) return rid;
        tile.Freeze(); // the cache relies on the pixels never changing; frozen tiles are copied before any write
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(tile.Pixels).CopyTo(_bytes);
        rid = RenderingServer.Texture2DCreate(Image.CreateFromData(Tile.Size, Tile.Size, false, Image.Format.Rgba8, _bytes));
        _textures[tile] = rid;
        return rid;
    }

    public void Dispose()
    {
        foreach (var s in _slots)
        {
            RenderingServer.FreeRid(s.Item);
            s.Material.Dispose();
        }
        _slots.Clear();
        foreach (var rid in _pairs.Values) RenderingServer.FreeRid(rid);
        _pairs.Clear();
        foreach (var rid in _textures.Values) RenderingServer.FreeRid(rid);
        _textures.Clear();
        if (_transparent.IsValid) RenderingServer.FreeRid(_transparent);
        _transparent = default;
    }

    /// <summary>Tiles compare by reference (frozen tiles are immutable, so the reference is the content).</summary>
    private sealed class PairComparer : IEqualityComparer<(Tile Onion, Tile? Cover)>
    {
        public static readonly PairComparer Instance = new();
        public bool Equals((Tile Onion, Tile? Cover) a, (Tile Onion, Tile? Cover) b) =>
            ReferenceEquals(a.Onion, b.Onion) && ReferenceEquals(a.Cover, b.Cover);
        public int GetHashCode((Tile Onion, Tile? Cover) p) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(p.Onion), p.Cover is null ? 0 : RuntimeHelpers.GetHashCode(p.Cover));
    }
}
