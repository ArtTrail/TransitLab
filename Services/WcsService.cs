using System;

namespace TransitLab.Services;

/// <summary>
/// Minimal FITS WCS helper: reads CD-matrix or CDELT+PC-matrix keywords, plus SIP distortion
/// terms (issue #101), and converts between sky coordinates and pixel coordinates using the
/// gnomonic (TAN) projection, which is what ASTAP, StarFix and astrometry.net write.
/// Pixel coordinates are FITS 1-based throughout.
/// </summary>
public static class WcsService
{
    public record WcsInfo(
        double Crpix1, double Crpix2,
        double Crval1, double Crval2,   // RA, Dec in degrees
        double Cd11,   double Cd12,
        double Cd21,   double Cd22,     // CD matrix (degrees/pixel)
        SipDistortion? Sip = null);     // SIP terms, when the solution has them

    /// <summary>
    /// SIP (Simple Imaging Polynomial) distortion: forward A/B (pixel → corrected pixel) and,
    /// when the header has them, inverse AP/BP. Coefficient [p, q] multiplies u^p·v^q, where
    /// (u, v) is the offset from CRPIX. Missing coefficients are 0.
    /// </summary>
    public sealed record SipDistortion(
        double[,] A, int AOrder, double[,] B, int BOrder,
        double[,]? Ap, int ApOrder, double[,]? Bp, int BpOrder);

    /// <summary>
    /// Read WCS from a FITS header.  Returns null if required keywords are absent.
    /// Supports CD matrix (CD1_1 etc.) and CDELT+PC matrix, and SIP distortion terms.
    /// </summary>
    public static WcsInfo? ReadWcs(FitsHeaderService.FitsHeader hdr)
    {
        var crpix1 = hdr.GetDouble("CRPIX1");
        var crpix2 = hdr.GetDouble("CRPIX2");
        var crval1 = hdr.GetDouble("CRVAL1");
        var crval2 = hdr.GetDouble("CRVAL2");
        if (crpix1 is null || crpix2 is null || crval1 is null || crval2 is null)
            return null;

        double cd11, cd12, cd21, cd22;

        // PC+CDELT takes precedence over CD when a header has both, as WCSLIB (and so astropy and
        // EXOTIC) does. Measured in FluxLab on a real solved frame: CD and CDELT×PC differed by
        // 0.1% in scale, ~3 px at the corners; CDELT×PC matched astropy exactly.
        bool hasPc = hdr.GetDouble("PC1_1") is not null || hdr.GetDouble("PC1_2") is not null ||
                     hdr.GetDouble("PC2_1") is not null || hdr.GetDouble("PC2_2") is not null;
        var c11 = hdr.GetDouble("CD1_1");
        if (c11 is not null && !hasPc)
        {
            cd11 = c11.Value;
            cd12 = hdr.GetDouble("CD1_2") ?? 0.0;
            cd21 = hdr.GetDouble("CD2_1") ?? 0.0;
            cd22 = hdr.GetDouble("CD2_2") ?? 0.0;
        }
        else
        {
            var cdelt1 = hdr.GetDouble("CDELT1") ?? (hasPc ? 1.0 : null);
            var cdelt2 = hdr.GetDouble("CDELT2") ?? (hasPc ? 1.0 : null);
            if (cdelt1 is null || cdelt2 is null) return null;
            var pc11 = hdr.GetDouble("PC1_1") ?? 1.0;
            var pc12 = hdr.GetDouble("PC1_2") ?? 0.0;
            var pc21 = hdr.GetDouble("PC2_1") ?? 0.0;
            var pc22 = hdr.GetDouble("PC2_2") ?? 1.0;
            cd11 = cdelt1.Value * pc11;
            cd12 = cdelt1.Value * pc12;
            cd21 = cdelt2.Value * pc21;
            cd22 = cdelt2.Value * pc22;
        }

        return new WcsInfo(crpix1.Value, crpix2.Value,
                           crval1.Value, crval2.Value,
                           cd11, cd12, cd21, cd22, ReadSip(hdr));
    }

    /// <summary>
    /// The header's SIP terms, or null without A_ORDER/B_ORDER (behaviour then is exactly the
    /// plain linear solution). Like astropy, the terms are used whenever they are present.
    /// </summary>
    private static SipDistortion? ReadSip(FitsHeaderService.FitsHeader hdr)
    {
        var (a, aOrder)   = ReadPoly(hdr, "A");
        var (b, bOrder)   = ReadPoly(hdr, "B");
        if (a is null || b is null) return null;
        var (ap, apOrder) = ReadPoly(hdr, "AP");
        var (bp, bpOrder) = ReadPoly(hdr, "BP");
        if (ap is null || bp is null) { ap = bp = null; apOrder = bpOrder = 0; }
        return new SipDistortion(a, aOrder, b, bOrder, ap, apOrder, bp, bpOrder);
    }

    private static (double[,]? C, int Order) ReadPoly(FitsHeaderService.FitsHeader hdr, string prefix)
    {
        if (hdr.GetInt($"{prefix}_ORDER") is not int order || order < 1 || order > 9) return (null, 0);
        var c = new double[order + 1, order + 1];
        for (int p = 0; p <= order; p++)
            for (int q = 0; q <= order - p; q++)
                c[p, q] = hdr.GetDouble($"{prefix}_{p}_{q}") ?? 0.0;
        return (c, order);
    }

    private static double Poly(double[,] c, int order, double u, double v)
    {
        double sum = 0.0, up = 1.0;
        for (int p = 0; p <= order; p++)
        {
            double vq = 1.0;
            for (int q = 0; q <= order - p; q++)
            {
                sum += c[p, q] * up * vq;
                vq *= v;
            }
            up *= u;
        }
        return sum;
    }

    /// <summary>
    /// Convert sky (RA/Dec in decimal degrees) → FITS pixel (1-based), rounded to whole pixels.
    /// Returns null if the point is behind the tangent plane or the CD matrix is degenerate.
    /// </summary>
    public static (int X, int Y)? SkyToPixel(WcsInfo wcs, double ra, double dec) =>
        SkyToPixelExact(wcs, ra, dec) is { } p ? ((int)Math.Round(p.X), (int)Math.Round(p.Y)) : null;

    /// <summary>
    /// Convert sky (RA/Dec in decimal degrees) → FITS pixel (1-based), sub-pixel. Applies the
    /// SIP inverse (AP/BP, or a numerical inversion of A/B when the header has no inverse).
    /// </summary>
    public static (double X, double Y)? SkyToPixelExact(WcsInfo wcs, double ra, double dec)
    {
        double alpha0 = wcs.Crval1 * Math.PI / 180.0;
        double delta0 = wcs.Crval2 * Math.PI / 180.0;
        double alpha  = ra  * Math.PI / 180.0;
        double delta  = dec * Math.PI / 180.0;

        double denom = Math.Sin(delta0) * Math.Sin(delta)
                     + Math.Cos(delta0) * Math.Cos(delta) * Math.Cos(alpha - alpha0);
        if (Math.Abs(denom) < 1e-10) return null;

        double scale = 180.0 / Math.PI;
        double xi  = scale *  Math.Cos(delta) * Math.Sin(alpha - alpha0) / denom;
        double eta = scale * (Math.Cos(delta0) * Math.Sin(delta)
                            - Math.Sin(delta0) * Math.Cos(delta) * Math.Cos(alpha - alpha0)) / denom;

        // Invert CD matrix: [u, v] = CD^{-1} [xi, eta]  (u, v = SIP-corrected offsets from CRPIX)
        double det = wcs.Cd11 * wcs.Cd22 - wcs.Cd12 * wcs.Cd21;
        if (Math.Abs(det) < 1e-20) return null;

        double u = ( wcs.Cd22 * xi  - wcs.Cd12 * eta) / det;
        double v = (-wcs.Cd21 * xi  + wcs.Cd11 * eta) / det;

        if (wcs.Sip is { } sip)
        {
            if (sip.Ap is not null && sip.Bp is not null)
            {
                // Start from the header's inverse polynomial, then polish it against the forward
                // polynomial: the AP/BP fit is approximate (solvers fit it to ~0.01–0.1 px), the
                // forward A/B is the definition — astropy's all_world2pix does the same.
                double u0 = u + Poly(sip.Ap, sip.ApOrder, u, v);
                double v0 = v + Poly(sip.Bp, sip.BpOrder, u, v);
                (u, v) = InvertForward(sip, u, v, u0, v0);
            }
            else
            {
                (u, v) = InvertForward(sip, u, v, u, v);
            }
        }

        return (u + wcs.Crpix1, v + wcs.Crpix2);
    }

    /// <summary>Solve u + A(u,v) = U, v + B(u,v) = V for (u, v) by fixed-point iteration.</summary>
    private static (double U, double V) InvertForward(SipDistortion sip, double U, double V, double u, double v)
    {
        for (int i = 0; i < 50; i++)
        {
            double fu = u + Poly(sip.A, sip.AOrder, u, v) - U;
            double fv = v + Poly(sip.B, sip.BOrder, u, v) - V;
            if (Math.Abs(fu) < 1e-10 && Math.Abs(fv) < 1e-10) break;
            u -= fu; v -= fv;
        }
        return (u, v);
    }

    /// <summary>
    /// Convert FITS pixel (1-based) → sky (RA/Dec in decimal degrees); the inverse of
    /// <see cref="SkyToPixel"/> (gnomonic TAN projection, CD matrix, SIP forward terms).
    /// </summary>
    public static (double Ra, double Dec) PixelToSky(WcsInfo wcs, double x, double y)
    {
        double dx = x - wcs.Crpix1, dy = y - wcs.Crpix2;
        if (wcs.Sip is { } sip)
        {
            double du = Poly(sip.A, sip.AOrder, dx, dy);
            double dv = Poly(sip.B, sip.BOrder, dx, dy);
            dx += du; dy += dv;
        }
        double xi  = (wcs.Cd11 * dx + wcs.Cd12 * dy) * Math.PI / 180.0;
        double eta = (wcs.Cd21 * dx + wcs.Cd22 * dy) * Math.PI / 180.0;
        double alpha0 = wcs.Crval1 * Math.PI / 180.0;
        double delta0 = wcs.Crval2 * Math.PI / 180.0;

        double denom = Math.Cos(delta0) - eta * Math.Sin(delta0);
        double alpha = alpha0 + Math.Atan2(xi, denom);
        double delta = Math.Atan2(Math.Sin(delta0) + eta * Math.Cos(delta0), Math.Sqrt(xi * xi + denom * denom));

        double ra = alpha * 180.0 / Math.PI;
        ra = ((ra % 360.0) + 360.0) % 360.0;
        return (ra, delta * 180.0 / Math.PI);
    }
}
