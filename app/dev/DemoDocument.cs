using System;
using Gopaint.Core.Imaging;
using Gopaint.Core.Model;

namespace Gopaint.App.Dev;

/// <summary>Procedural test document used until "New/Open" exist (M6/M7): paper, faint shapes, empty ink layer.</summary>
public static class DemoDocument
{
    public static Document Create(int width = 1920, int height = 1080)
    {
        var paper = new uint[width * height];
        Array.Fill(paper, Rgba.Pack(250, 248, 242, 255));

        var shapes = new uint[width * height];
        DrawDisc(shapes, width, height, width * 0.35f, height * 0.5f, height * 0.3f, Rgba.Pack(255, 80, 40, 255));
        DrawDisc(shapes, width, height, width * 0.6f, height * 0.45f, height * 0.25f, Rgba.Pack(60, 120, 255, 255));

        return new DocumentBuilder(width, height)
            .AddRasterLayer("Paper", 1f, paper)
            .AddRasterLayer("Shapes", 0.35f, shapes)
            .AddRasterLayer("Ink")
            .Build();
    }

    private static void DrawDisc(uint[] px, int w, int h, float cx, float cy, float radius, uint straight)
    {
        int x0 = Math.Max(0, (int)(cx - radius - 2)), x1 = Math.Min(w - 1, (int)(cx + radius + 2));
        int y0 = Math.Max(0, (int)(cy - radius - 2)), y1 = Math.Min(h - 1, (int)(cy + radius + 2));
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                float d = MathF.Sqrt((x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy));
                float coverage = Math.Clamp(radius - d + 0.5f, 0f, 1f);
                if (coverage <= 0f) continue;
                byte a = (byte)(Rgba.A(straight) * coverage);
                px[y * w + x] = Rgba.Pack(Rgba.R(straight), Rgba.G(straight), Rgba.B(straight), a);
            }
        }
    }
}
