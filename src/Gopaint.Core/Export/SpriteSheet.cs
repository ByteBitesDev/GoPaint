using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.Core.Export;

/// <summary>
/// A sprite sheet's grid: <see cref="Columns"/> × <see cref="Rows"/> cells of <see cref="CellWidth"/> ×
/// <see cref="CellHeight"/>, <see cref="Padding"/> pixels between them and around the edge, filled row by row.
/// </summary>
public sealed record SpriteSheetLayout(int Cells, int Columns, int Rows, int CellWidth, int CellHeight, int Padding)
{
    public long WidthLong => Padding + (long)Columns * (CellWidth + Padding);
    public long HeightLong => Padding + (long)Rows * (CellHeight + Padding);
    public int Width => (int)Math.Min(int.MaxValue, WidthLong);
    public int Height => (int)Math.Min(int.MaxValue, HeightLong);

    /// <summary>Too big to write: a side over <see cref="SpriteSheet.MaxSide"/> or more than <see cref="SpriteSheet.MaxPixels"/> pixels.</summary>
    public bool TooLarge => WidthLong > SpriteSheet.MaxSide || HeightLong > SpriteSheet.MaxSide || WidthLong * HeightLong > SpriteSheet.MaxPixels;

    /// <summary>Where cell <paramref name="index"/> sits on the sheet.</summary>
    public PixelRect Cell(int index) => new(
        Padding + index % Columns * (CellWidth + Padding),
        Padding + index / Columns * (CellHeight + Padding),
        CellWidth, CellHeight);
}

/// <summary>
/// <see cref="ExportFormat.SpriteSheet"/>: the frames of the range in a grid in one PNG (<see cref="SpriteSheetOptions"/>),
/// plus — unless turned off — <c>name.json</c> describing it:
/// <code>
/// { "image": "name.png", "size": {w,h}, "frameSize": {w,h}, "fps", "columns", "rows", "padding",
///   "offset": {x,y},                  // where a (trimmed) cell sits in the full frame
///   "cells": [{x,y,w,h}, …],          // on the sheet
///   "frames": [{cell, frames, ms}, …] // playback order, holds merged; durations add up to the range
/// }
/// </code>
/// Two passes keep memory at one sheet plus one frame: the first renders every frame to find the distinct pictures
/// (holds, then a SHA-256 of the pixels for repeated cycles) and the trim box; the second renders each picture again
/// and copies it into its cell.
/// </summary>
public static class SpriteSheet
{
    /// <summary>The largest side Godot (and most GPUs) can load as one texture.</summary>
    public const int MaxSide = 16384;
    public const long MaxPixels = 1L << 28;

    /// <summary>
    /// The grid for <paramref name="cells"/> cells. <paramref name="columns"/> 0 picks the column count that makes the
    /// sheet closest to square; a fixed count is capped at the number of cells.
    /// </summary>
    public static SpriteSheetLayout Layout(int cells, int cellWidth, int cellHeight, int columns, int padding)
    {
        cells = Math.Max(1, cells);
        cellWidth = Math.Max(1, cellWidth);
        cellHeight = Math.Max(1, cellHeight);
        padding = Math.Max(0, padding);
        int cols = columns > 0
            ? Math.Min(columns, cells)
            : Math.Clamp((int)Math.Ceiling(Math.Sqrt(cells * (double)cellHeight / cellWidth)), 1, cells);
        int rows = (cells + cols - 1) / cols;
        return new SpriteSheetLayout(cells, cols, rows, cellWidth, cellHeight, padding);
    }

    /// <summary><c>dir/name.png</c> → <c>dir/name.json</c>.</summary>
    public static string JsonPath(string path) => Path.ChangeExtension(path, ".json");

    internal static void Export(Document doc, ExportOptions options, string path, List<string> written,
        IProgress<double>? progress, CancellationToken cancel)
    {
        var sheet = options.SheetOrDefault;
        bool trim = sheet.Trim && options.KeepsTransparency;
        int total = options.FrameCount;

        // Pass 1: which cell each frame shows, and the box the pictures' pixels fall in.
        var renderer = new FrameRenderer(doc, options);
        int fw = renderer.Width, fh = renderer.Height;
        var cellOf = new int[total];
        var firstFrameOf = new List<int>();
        var known = new Dictionary<UInt128, int>();
        Span<byte> digest = stackalloc byte[32];
        int minX = fw, minY = fh, maxX = -1, maxY = -1;
        for (int i = 0; i < total; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var pixels = renderer.Render(options.FirstFrame + i, out bool hold);
            if (sheet.SkipHolds && hold && i > 0)
            {
                cellOf[i] = cellOf[i - 1];
            }
            else
            {
                int cell = -1;
                UInt128 key = default;
                if (sheet.SkipHolds)
                {
                    SHA256.HashData(MemoryMarshal.AsBytes(pixels.AsSpan()), digest);
                    key = MemoryMarshal.Read<UInt128>(digest);
                    if (known.TryGetValue(key, out int seen)) cell = seen;
                }
                if (cell < 0)
                {
                    cell = firstFrameOf.Count;
                    firstFrameOf.Add(i);
                    if (sheet.SkipHolds) known[key] = cell;
                    if (trim) GrowBox(pixels, fw, fh, ref minX, ref minY, ref maxX, ref maxY);
                }
                cellOf[i] = cell;
            }
            progress?.Report(0.5 * (i + 1) / total);
        }

        var content = !trim ? new PixelRect(0, 0, fw, fh)
            : maxX < 0 ? new PixelRect(0, 0, 1, 1) // nothing visible anywhere
            : new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        var layout = Layout(firstFrameOf.Count, content.Width, content.Height, sheet.Columns, sheet.Padding);
        if (layout.TooLarge)
            throw new InvalidOperationException(
                $"The sprite sheet would be {layout.WidthLong} × {layout.HeightLong} pixels; the limit is {MaxSide} on a side. " +
                "Use a smaller scale, fewer frames, trimming or a different column count.");

        // Pass 2: each distinct picture into its cell.
        int sw = layout.Width, sh = layout.Height;
        var image = new uint[sw * sh];
        if (!options.KeepsTransparency) Array.Fill(image, options.Background | 0xFF000000u);
        renderer = new FrameRenderer(doc, options);
        for (int c = 0; c < firstFrameOf.Count; c++)
        {
            cancel.ThrowIfCancellationRequested();
            var pixels = renderer.Render(options.FirstFrame + firstFrameOf[c], out _);
            var cell = layout.Cell(c);
            for (int y = 0; y < content.Height; y++)
                pixels.AsSpan((content.Y + y) * fw + content.X, content.Width).CopyTo(image.AsSpan((cell.Y + y) * sw + cell.X));
            progress?.Report(0.5 + 0.45 * (c + 1) / firstFrameOf.Count);
        }

        written.Add(path);
        PngWriter.WriteFile(path, image, sw, sh);
        if (sheet.WriteJson)
        {
            string json = JsonPath(path);
            written.Add(json);
            string tmp = json + ".tmp";
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                WriteJson(file, Path.GetFileName(path), layout, fw, fh, content, cellOf, doc.Fps);
            File.Move(tmp, json, overwrite: true);
        }
        progress?.Report(1);
    }

    private static void GrowBox(uint[] pixels, int w, int h, ref int minX, ref int minY, ref int maxX, ref int maxY)
    {
        for (int y = 0; y < h; y++)
        {
            var row = pixels.AsSpan(y * w, w);
            int first = -1, last = -1;
            for (int x = 0; x < w; x++)
                if (Rgba.A(row[x]) != 0) { first = x; break; }
            if (first < 0) continue;
            for (int x = w - 1; x >= first; x--)
                if (Rgba.A(row[x]) != 0) { last = x; break; }
            minX = Math.Min(minX, first);
            maxX = Math.Max(maxX, last);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }
    }

    private static void WriteJson(Stream stream, string imageName, SpriteSheetLayout layout, int frameW, int frameH,
        PixelRect content, int[] cellOf, int fps)
    {
        using var j = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        j.WriteStartObject();
        j.WriteString("image", imageName);
        WriteSize(j, "size", layout.Width, layout.Height);
        WriteSize(j, "frameSize", frameW, frameH);
        j.WriteNumber("fps", fps);
        j.WriteNumber("columns", layout.Columns);
        j.WriteNumber("rows", layout.Rows);
        j.WriteNumber("padding", layout.Padding);
        j.WriteStartObject("offset");
        j.WriteNumber("x", content.X);
        j.WriteNumber("y", content.Y);
        j.WriteEndObject();

        j.WriteStartArray("cells");
        for (int c = 0; c < layout.Cells; c++)
        {
            var r = layout.Cell(c);
            j.WriteStartObject();
            j.WriteNumber("x", r.X);
            j.WriteNumber("y", r.Y);
            j.WriteNumber("w", r.Width);
            j.WriteNumber("h", r.Height);
            j.WriteEndObject();
        }
        j.WriteEndArray();

        // Runs of the same cell, timed like the GIF delays: rounded at the boundaries so the durations add up exactly.
        long Ms(int frame) => (long)Math.Round(frame * 1000.0 / fps);
        j.WriteStartArray("frames");
        for (int start = 0; start < cellOf.Length;)
        {
            int end = start + 1;
            while (end < cellOf.Length && cellOf[end] == cellOf[start]) end++;
            j.WriteStartObject();
            j.WriteNumber("cell", cellOf[start]);
            j.WriteNumber("frames", end - start);
            j.WriteNumber("ms", Ms(end) - Ms(start));
            j.WriteEndObject();
            start = end;
        }
        j.WriteEndArray();
        j.WriteEndObject();
    }

    private static void WriteSize(Utf8JsonWriter j, string name, int w, int h)
    {
        j.WriteStartObject(name);
        j.WriteNumber("w", w);
        j.WriteNumber("h", h);
        j.WriteEndObject();
    }
}
