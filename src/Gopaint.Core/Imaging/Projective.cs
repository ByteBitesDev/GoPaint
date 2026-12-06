namespace Gopaint.Core.Imaging;

/// <summary>
/// A 2D projective map (3×3 matrix, row-major): x' = (M00·x + M01·y + M02) / w, y' = (M10·x + M11·y + M12) / w,
/// w = M20·x + M21·y + M22. Affine when M20 = M21 = 0 and M22 = 1. Coordinates are document pixels with pixel
/// (x, y) covering [x, x+1) × [y, y+1), so a pixel's centre is (x + 0.5, y + 0.5).
/// </summary>
public readonly record struct Projective(
    double M00, double M01, double M02,
    double M10, double M11, double M12,
    double M20, double M21, double M22)
{
    private const double Eps = 1e-9;

    public static Projective Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    public static Projective Translate(double dx, double dy) => new(1, 0, dx, 0, 1, dy, 0, 0, 1);

    public static Projective Scale(double sx, double sy) => new(sx, 0, 0, 0, sy, 0, 0, 0, 1);

    /// <summary>Scales about (<paramref name="cx"/>, <paramref name="cy"/>).</summary>
    public static Projective Scale(double sx, double sy, double cx, double cy) =>
        Translate(cx, cy) * Scale(sx, sy) * Translate(-cx, -cy);

    /// <summary>Rotates by <paramref name="radians"/> (clockwise on screen, since y points down).</summary>
    public static Projective Rotate(double radians)
    {
        double c = Math.Cos(radians), s = Math.Sin(radians);
        // Snap exact quarter turns so 90° rotations stay pixel-exact.
        if (Math.Abs(c) < 1e-12) c = 0;
        if (Math.Abs(s) < 1e-12) s = 0;
        return new(c, -s, 0, s, c, 0, 0, 0, 1);
    }

    /// <summary>Rotates about (<paramref name="cx"/>, <paramref name="cy"/>).</summary>
    public static Projective Rotate(double radians, double cx, double cy) =>
        Translate(cx, cy) * Rotate(radians) * Translate(-cx, -cy);

    /// <summary>Shear: x' = x + kx·y, y' = y + ky·x.</summary>
    public static Projective Skew(double kx, double ky) => new(1, kx, 0, ky, 1, 0, 0, 0, 1);

    /// <summary>Mirrors about the vertical line x = <paramref name="cx"/>.</summary>
    public static Projective MirrorX(double cx) => new(-1, 0, 2 * cx, 0, 1, 0, 0, 0, 1);

    /// <summary>Mirrors about the horizontal line y = <paramref name="cy"/>.</summary>
    public static Projective MirrorY(double cy) => new(1, 0, 0, 0, -1, 2 * cy, 0, 0, 1);

    /// <summary>a·b: apply <paramref name="b"/> first, then <paramref name="a"/>.</summary>
    public static Projective operator *(Projective a, Projective b) => new(
        a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20,
        a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21,
        a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
        a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20,
        a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21,
        a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
        a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20,
        a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21,
        a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22);

    public bool IsAffine => Math.Abs(M20) < Eps && Math.Abs(M21) < Eps && Math.Abs(M22 - 1) < Eps;

    public bool IsIdentity => this.Normalized() is var n && Near(n.M00, 1) && Near(n.M01, 0) && Near(n.M02, 0)
        && Near(n.M10, 0) && Near(n.M11, 1) && Near(n.M12, 0) && Near(n.M20, 0) && Near(n.M21, 0);

    /// <summary>
    /// True when pixel centres land exactly on pixel centres: an integer translation combined with mirrors and quarter
    /// turns. Such a map moves whole pixels, so it is lossless (no filtering).
    /// </summary>
    public bool IsPixelExact
    {
        get
        {
            var n = Normalized();
            if (!n.IsAffine) return false;
            bool permutation = (IsUnit(n.M00) && IsUnit(n.M11) && Near(n.M01, 0) && Near(n.M10, 0))
                || (IsUnit(n.M01) && IsUnit(n.M10) && Near(n.M00, 0) && Near(n.M11, 0));
            if (!permutation) return false;
            // Centre (x+.5, y+.5) maps to (±x ± .5 + t): a centre again iff t is an integer.
            return Near(n.M02, Math.Round(n.M02), 1e-6) && Near(n.M12, Math.Round(n.M12), 1e-6);
        }
    }

    /// <summary>Scaled so that M22 = 1 (when it isn't ~0).</summary>
    public Projective Normalized() => Math.Abs(M22) < Eps || M22 == 1 ? this
        : new(M00 / M22, M01 / M22, M02 / M22, M10 / M22, M11 / M22, M12 / M22, M20 / M22, M21 / M22, 1);

    public (double X, double Y) Apply(double x, double y)
    {
        double w = M20 * x + M21 * y + M22;
        return ((M00 * x + M01 * y + M02) / w, (M10 * x + M11 * y + M12) / w);
    }

    /// <summary>The homogeneous w at (x, y): positive on the side of the horizon the picture is on.</summary>
    public double W(double x, double y) => M20 * x + M21 * y + M22;

    public double Determinant =>
        M00 * (M11 * M22 - M12 * M21) - M01 * (M10 * M22 - M12 * M20) + M02 * (M10 * M21 - M11 * M20);

    /// <summary>The inverse map; throws for a singular matrix.</summary>
    public Projective Inverse()
    {
        double det = Determinant;
        if (Math.Abs(det) < 1e-15) throw new InvalidOperationException("The transform is singular.");
        double inv = 1 / det;
        return new Projective(
            (M11 * M22 - M12 * M21) * inv, (M02 * M21 - M01 * M22) * inv, (M01 * M12 - M02 * M11) * inv,
            (M12 * M20 - M10 * M22) * inv, (M00 * M22 - M02 * M20) * inv, (M02 * M10 - M00 * M12) * inv,
            (M10 * M21 - M11 * M20) * inv, (M01 * M20 - M00 * M21) * inv, (M00 * M11 - M01 * M10) * inv).Normalized();
    }

    public bool TryInverse(out Projective inverse)
    {
        if (Math.Abs(Determinant) < 1e-15 || !double.IsFinite(Determinant)) { inverse = Identity; return false; }
        inverse = Inverse();
        return true;
    }

    /// <summary>
    /// The map taking the corners of <paramref name="src"/> (top-left, top-right, bottom-right, bottom-left) to
    /// <paramref name="p0"/>…<paramref name="p3"/> — affine when the quad is a parallelogram, otherwise a perspective.
    /// </summary>
    public static Projective FromQuad(double srcX, double srcY, double srcW, double srcH,
        (double X, double Y) p0, (double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3)
    {
        if (srcW <= 0 || srcH <= 0) throw new ArgumentException("Empty source rectangle.");
        // Unit square → quad (Heckbert), composed with rect → unit square.
        double sx = p0.X - p1.X + p2.X - p3.X, sy = p0.Y - p1.Y + p2.Y - p3.Y;
        double a, b, c = p0.X, d, e, f = p0.Y, g, h;
        if (Math.Abs(sx) < 1e-12 && Math.Abs(sy) < 1e-12)
        {
            a = p1.X - p0.X; b = p3.X - p0.X;
            d = p1.Y - p0.Y; e = p3.Y - p0.Y;
            g = 0; h = 0;
        }
        else
        {
            double dx1 = p1.X - p2.X, dx2 = p3.X - p2.X, dy1 = p1.Y - p2.Y, dy2 = p3.Y - p2.Y;
            double den = dx1 * dy2 - dx2 * dy1;
            if (Math.Abs(den) < 1e-12) throw new ArgumentException("Degenerate quad.");
            g = (sx * dy2 - dx2 * sy) / den;
            h = (dx1 * sy - sx * dy1) / den;
            a = p1.X - p0.X + g * p1.X; b = p3.X - p0.X + h * p3.X;
            d = p1.Y - p0.Y + g * p1.Y; e = p3.Y - p0.Y + h * p3.Y;
        }
        var unitToQuad = new Projective(a, b, c, d, e, f, g, h, 1);
        var rectToUnit = new Projective(1 / srcW, 0, -srcX / srcW, 0, 1 / srcH, -srcY / srcH, 0, 0, 1);
        return (unitToQuad * rectToUnit).Normalized();
    }

    private static bool Near(double a, double b, double eps = 1e-9) => Math.Abs(a - b) < eps;
    private static bool IsUnit(double v) => Near(Math.Abs(v), 1);
}
