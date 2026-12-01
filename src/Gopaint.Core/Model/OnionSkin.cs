namespace Gopaint.Core.Model;

/// <summary>A neighbouring drawing to show as an onion skin. <paramref name="Step"/>: -1 = previous drawing, +1 = next, …</summary>
public readonly record struct OnionCel(RasterCel Cel, int Step);

/// <summary>
/// Picks onion-skin drawings Krita-style: stepping by drawing, not by frame. Holds count once, blank keys are
/// skipped, and a drawing is never shown twice — not the current one, and not again when a cycle reuses it.
/// </summary>
public static class OnionSkin
{
    /// <summary>
    /// Up to <paramref name="back"/> previous and <paramref name="forward"/> next drawings of
    /// <paramref name="track"/> around <paramref name="frame"/>; keys at or past <paramref name="frameCount"/> are
    /// ignored. Nearest first in each direction.
    /// </summary>
    public static List<OnionCel> Neighbours(Track<RasterCel> track, int frame, int back, int forward, int frameCount)
    {
        var result = new List<OnionCel>(back + forward);
        var keys = track.Keys;
        int current = -1; // index of the key in effect at frame
        for (int i = 0; i < keys.Count && keys[i].Key <= frame; i++) current = i;

        var seen = new HashSet<CelId>();
        if (current >= 0 && keys[current].Value is { } shown) seen.Add(shown);

        int step = 0;
        for (int i = current - 1; i >= 0 && step < back; i--)
        {
            if (keys[i].Value is not { } id || !seen.Add(id)) continue;
            result.Add(new OnionCel(track.Library[id], -++step));
        }
        step = 0;
        for (int i = current + 1; i < keys.Count && step < forward && keys[i].Key < frameCount; i++)
        {
            if (keys[i].Value is not { } id || !seen.Add(id)) continue;
            result.Add(new OnionCel(track.Library[id], ++step));
        }
        return result;
    }
}
