using System.Runtime.CompilerServices;

namespace Gopaint.Core.Imaging;

/// <summary>
/// Packed RGBA8 helpers. Pixels are stored as <c>uint</c> = R | G&lt;&lt;8 | B&lt;&lt;16 | A&lt;&lt;24, which is
/// byte order R,G,B,A on little-endian hosts — identical to Godot's <c>Image.Format.Rgba8</c>.
/// Canvas pixels are always <b>premultiplied</b> unless a method says otherwise.
/// </summary>
public static class Rgba
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Pack(byte r, byte g, byte b, byte a) =>
        r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte R(uint p) => (byte)p;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte G(uint p) => (byte)(p >> 8);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte B(uint p) => (byte)(p >> 16);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte A(uint p) => (byte)(p >> 24);

    /// <summary>Exact round(x / 255) for x in [0, 255*255].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Div255(uint x)
    {
        x += 128;
        return (x + (x >> 8)) >> 8;
    }

    /// <summary>Converts a straight-alpha pixel to premultiplied.</summary>
    public static uint Premultiply(uint straight)
    {
        uint a = A(straight);
        if (a == 255) return straight;
        if (a == 0) return 0;
        return Pack((byte)Div255(R(straight) * a), (byte)Div255(G(straight) * a), (byte)Div255(B(straight) * a), (byte)a);
    }

    /// <summary>Converts a premultiplied pixel to straight alpha (lossy for low alpha).</summary>
    public static uint Unpremultiply(uint premul)
    {
        uint a = A(premul);
        if (a == 255 || a == 0) return a == 0 ? 0 : premul;
        uint half = a / 2;
        return Pack(
            (byte)Math.Min(255u, (R(premul) * 255 + half) / a),
            (byte)Math.Min(255u, (G(premul) * 255 + half) / a),
            (byte)Math.Min(255u, (B(premul) * 255 + half) / a),
            (byte)a);
    }
}
