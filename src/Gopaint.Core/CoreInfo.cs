namespace Gopaint.Core;

/// <summary>Assembly marker and shared constants for the Godot-free core.</summary>
public static class CoreInfo
{
    /// <summary>Edge length in pixels of a canvas tile (tiles are square, RGBA8 premultiplied).</summary>
    public const int TileSize = 256;

    /// <summary>Version written to .gopaint manifests; bump on any breaking format change.</summary>
    public const int FileFormatVersion = 3; // 2: video layers + audio (media.bin); 3: video placement (kept by crop)
}
