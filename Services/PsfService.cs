using System;
using System.Collections.Generic;
using System.Linq;

namespace TransitLab.Services;

/// <summary>
/// Measures PSF quality (FWHM, SNR, saturation) from FITS pixel data using
/// weighted 2nd-moment analysis — no external library required.
/// </summary>
public static class PsfService
{
    // ── Public result type ────────────────────────────────────────────────────

    public record PsfResult(
        bool   Success,
        double FwhmX,
        double FwhmY,
        double FwhmMean,
        double PeakAdu,
        double Snr,
        bool   Saturated,
        string Message = "");

    // ── FITS pixel reader ─────────────────────────────────────────────────────

    /// <summary>
    /// Read the primary image plane of a FITS file (uncompressed or Rice/GZIP .fz).
    /// Returns float[row, col] (NAXIS2 × NAXIS1), FITS origin (row 0 = bottom).
    /// Returns null on failure.
    /// </summary>
    public static float[,]? ReadFitsPixels(string path)
    {
        try
        {
            var img = FitsImageService.Load(path);
            if (img.Width == 0 || img.Height == 0) return null;
            if ((long)img.Width * img.Height * 4 > 600_000_000L) return null;  // 600 MB sanity cap

            // float[,] is stored contiguously in row-major order, matching img.Pixels layout.
            var image = new float[img.Height, img.Width];
            Buffer.BlockCopy(img.Pixels, 0, image, 0, img.Pixels.Length * sizeof(float));

            return image;
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[PSF] FITS pixel read failed: {ex.Message}");
            return null;
        }
    }

    // ── Header-derived detector parameters ────────────────────────────────────

    /// <summary>Detector saturation in ADU, using the same Cecilia convention as EXOTIC.</summary>
    /// <summary>
    /// True when the frame is stored as floating-point numbers and the header gives no SATURATE
    /// level. Such frames (e.g. calibrated frames saved by ccdproc or other calibration software)
    /// no longer show the camera's limit in their storage type, so it must be read from the pixels.
    /// </summary>
    public static bool SaturationUnknownFloat(FitsHeaderService.FitsHeader hdr)
        => (hdr.GetInt("BITPIX") ?? 16) < 0
           && !(hdr.GetDouble("SATURATE") is double s && double.IsFinite(s) && s > 0);

    /// <summary>
    /// Saturation level using the pixels as well as the header. For floating-point frames with no
    /// SATURATE card whose brightest pixel fits a 16-bit camera (at most 15% above 65535, the
    /// headroom calibration can add by dividing by a flat), the level is 65535. Measured on an
    /// ASI183MM 2×2 night (WASP-12, 2025-12-15): raw frames clip at 65504, the calibrated float
    /// copies at up to 67,073, and the header-only estimate (1e9) let clipped stars through as
    /// comparison stars. Otherwise the header-only estimate is returned.
    /// </summary>
    public static double EstimateSaturation(FitsHeaderService.FitsHeader hdr, float[] pixels)
    {
        double sat = EstimateSaturation(hdr);
        if (!SaturationUnknownFloat(hdr)) return sat;
        double max = 0;
        foreach (var v in pixels) if (v > max && float.IsFinite(v)) max = v;
        return max > 0 && max <= 1.15 * 65535 ? 65535 : sat;
    }

    public static double EstimateSaturation(FitsHeaderService.FitsHeader hdr, float[,] pixels)
    {
        double sat = EstimateSaturation(hdr);
        if (!SaturationUnknownFloat(hdr)) return sat;
        double max = 0;
        foreach (var v in pixels) if (v > max && float.IsFinite(v)) max = v;
        return max > 0 && max <= 1.15 * 65535 ? 65535 : sat;
    }

    public static double EstimateSaturation(FitsHeaderService.FitsHeader hdr)
    {
        var sat = hdr.GetDouble("SATURATE");
        bool hasSaturation = sat.HasValue && double.IsFinite(sat.Value) && sat.Value > 0;
        // EXOTIC writes the summed-pixel saturation when it bins an image itself.
        if (hdr.Get("EXOBIN").Trim() == "2x2" && hasSaturation) return sat!.Value;
        // Cecilia's 12-bit detector is stored in 16-bit FITS pixels. BITPIX is
        // the storage type, not the detector's saturation, even with a nominal
        // SATURATE card describing the storage range.
        if (hdr.Get("TELESCOP").Trim().Equals("Cecilia", StringComparison.OrdinalIgnoreCase))
            return 4096.0;
        if (hasSaturation) return sat!.Value;

        int    bitpix = hdr.GetInt("BITPIX") ?? 16;
        double bzero  = hdr.GetDouble("BZERO") ?? 0.0;

        return bitpix switch
        {
            16  => bzero > 0 ? 65535.0 : 32767.0,
            32  => 2_147_483_647.0,
            8   => 255.0,
            -32 => 1e9,
            -64 => 1e9,
            _   => 60_000.0
        };
    }

    /// <summary>
    /// Return a positive detector gain from FITS, then the Cecilia default used by EXOTIC.
    /// </summary>
    public static double GetGain(FitsHeaderService.FitsHeader hdr)
    {
        // Unambiguous e-/ADU keywords: trust any positive value.
        foreach (var key in new[] { "EGAIN", "EPERADU", "E_PER_ADU", "GAIN_EAD" })
        {
            var gain = hdr.GetDouble(key);
            if (gain.HasValue && double.IsFinite(gain.Value) && gain.Value > 0) return gain.Value;
        }
        // Ambiguous keywords: many capture programs (SharpCap, ASIAIR, NINA for ZWO/QHY)
        // write the camera's gain SETTING here (e.g. GAIN = 100 or 139), not e-/ADU.
        // Stone SNR scales ~sqrt(gain), so a setting misread as e-/ADU inflates SNR and
        // lets faint comps pass the SNR bar. Only accept a plausible e-/ADU value.
        foreach (var key in new[] { "CCDGAIN", "GAIN" })
        {
            var gain = hdr.GetDouble(key);
            if (gain.HasValue && double.IsFinite(gain.Value) && gain.Value is >= 0.1 and <= 10.0) return gain.Value;
        }
        if (hdr.Get("TELESCOP").Trim().Equals("Cecilia", StringComparison.OrdinalIgnoreCase))
            return 53.6;

        return 1.0;
    }

    // ── PSF measurement ───────────────────────────────────────────────────────

    /// <summary>
    /// Measure PSF quality for a star near (cx, cy):
    ///   • Centroid refined from the catalog position (a star more than 4 px away is "not found")
    ///   • FWHM_x / FWHM_y from Gaussian-weighted second moments (iterated to the star's width)
    ///   • Aperture photometry around the centroid: radius <paramref name="apertureRadiusPx"/>
    ///     (one radius for the whole frame) or 1.5×this star's FWHM; sky = median of an annulus
    ///     just outside the aperture, sky noise = the annulus's measured scatter (MAD), so read
    ///     noise, bias and real sky all count and a neighbour in the annulus doesn't skew it
    ///   • Peak / saturation inside the aperture only (a neighbour can't make a star "saturated")
    ///
    /// Before 2.10.4 the aperture sat on the catalog position, used 2×FWHM from moments of
    /// zero-clipped pixels (noise inflated faint stars' FWHM, so their apertures held up to
    /// ~2,000 px of clipped-positive noise) and took the peak anywhere in a 21×21 box; SNR then
    /// barely tracked brightness. Returns a PsfResult; never throws.
    /// </summary>
    public static PsfResult Measure(
        float[,] image, int cx, int cy,
        double saturationAdu, double gainEPerAdu, double? apertureRadiusPx = null)
    {
        try { return MeasureCore(image, cx, cy, saturationAdu, gainEPerAdu, apertureRadiusPx); }
        catch (Exception ex) { return Fail(ex.Message); }
    }

    private static (double Median, double Sigma, int Count) Annulus(
        float[,] image, double x0, double y0, double rIn, double rOut)
    {
        int rows = image.GetLength(0), cols = image.GetLength(1);
        var vals = new List<float>();
        int ext = (int)Math.Ceiling(rOut) + 1;
        int ix = (int)Math.Round(x0), iy = (int)Math.Round(y0);
        for (int dy = -ext; dy <= ext; dy++)
        {
            int ry = iy + dy; if (ry < 0 || ry >= rows) continue;
            for (int dx = -ext; dx <= ext; dx++)
            {
                int rx = ix + dx; if (rx < 0 || rx >= cols) continue;
                double r = Math.Sqrt((rx - x0) * (rx - x0) + (ry - y0) * (ry - y0));
                if (r >= rIn && r <= rOut) vals.Add(image[ry, rx]);
            }
        }
        if (vals.Count == 0) return (0, 0, 0);
        vals.Sort();
        double med = vals[vals.Count / 2];
        var dev = vals.Select(v => Math.Abs(v - med)).OrderBy(v => v).ToList();
        double sig = 1.4826 * dev[dev.Count / 2];
        // Level = mean of the values within 3σ of the median. Integer frames make the median
        // move in whole-ADU steps, and a 1-ADU sky error summed over an aperture is a real
        // fraction of a faint star's flux; the clipped mean isn't quantised that way.
        double lim = Math.Max(3 * sig, 1.0);
        var kept = vals.Where(v => Math.Abs(v - med) <= lim).ToList();
        double level = kept.Count > 0 ? kept.Average(v => (double)v) : med;
        if (sig <= 0 && kept.Count > 1)
            sig = Math.Sqrt(kept.Average(v => (v - level) * (v - level)));
        return (level, sig, vals.Count);
    }

    private static PsfResult MeasureCore(
        float[,] image, int cx, int cy,
        double saturationAdu, double gainEPerAdu, double? apertureRadiusPx)
    {
        int rows = image.GetLength(0);
        int cols = image.GetLength(1);
        const int maxShift = 4;

        // ── 1. Coarse sky (13–18 px) for centroiding ──────────────────────────
        if (cx < 20 || cy < 20 || cx > cols - 21 || cy > rows - 21)
            return Fail("Near image edge");
        var (bg0, sd0, n0) = Annulus(image, cx, cy, 13, 18);
        if (n0 < 12) return Fail("Insufficient sky pixels");

        // ── 2. Centroid: pixels > 2σ above sky within 6 px, 3 iterations ─────
        double xc = cx, yc = cy;
        for (int it = 0; it < 3; it++)
        {
            double sw = 0, sx = 0, sy = 0;
            int ix = (int)Math.Round(xc), iy = (int)Math.Round(yc);
            for (int dy = -6; dy <= 6; dy++)
                for (int dx = -6; dx <= 6; dx++)
                {
                    if (dx * dx + dy * dy > 36) continue;
                    double v = image[iy + dy, ix + dx] - bg0;
                    if (v <= 2 * sd0) continue;
                    sw += v; sx += v * (ix + dx); sy += v * (iy + dy);
                }
            if (sw <= 0) return Fail("No star above the sky at this position");
            xc = sx / sw; yc = sy / sw;
            if (Math.Abs(xc - cx) > maxShift || Math.Abs(yc - cy) > maxShift)
                return Fail("No star at the catalog position (brightest light is a neighbour)");
        }

        // ── 3. FWHM: Gaussian-weighted second moments, iterated ─────────────
        // Weighting by a Gaussian of the current width keeps far pixels (where a small sky error,
        // multiplied by r², used to swamp a faint star) out of the sums. For a Gaussian star of
        // width σ and weight width s, the weighted moment m satisfies σ² = m·s² / (s² − m).
        double sigX = 2.0, sigY = 2.0;
        bool haveSigma = false;
        for (int it = 0; it < 8; it++)
        {
            double s = Math.Sqrt((sigX * sigX + sigY * sigY) / 2);
            double win = Math.Clamp(4.0 * s, 4.0, 15.0);
            double sw = 0, sxx = 0, syy = 0;
            int ext = (int)Math.Ceiling(win);
            int ix = (int)Math.Round(xc), iy = (int)Math.Round(yc);
            for (int dy = -ext; dy <= ext; dy++)
            {
                int ry = iy + dy; if (ry < 0 || ry >= rows) continue;
                for (int dx = -ext; dx <= ext; dx++)
                {
                    int rx = ix + dx; if (rx < 0 || rx >= cols) continue;
                    double ex = rx - xc, ey = ry - yc, r2 = ex * ex + ey * ey;
                    if (r2 > win * win) continue;
                    double v = (image[ry, rx] - bg0) * Math.Exp(-r2 / (2 * s * s));
                    sw += v; sxx += v * ex * ex; syy += v * ey * ey;
                }
            }
            if (sw <= 0 || sxx <= 0 || syy <= 0)
            {
                if (!haveSigma) return Fail("No flux above background");
                break;   // keep the last good estimate
            }
            double s2 = s * s;
            double mx = Math.Min(sxx / sw, 0.95 * s2), my = Math.Min(syy / sw, 0.95 * s2);
            double nx = Math.Clamp(Math.Sqrt(mx * s2 / (s2 - mx)), 0.4, 25);
            double ny = Math.Clamp(Math.Sqrt(my * s2 / (s2 - my)), 0.4, 25);
            bool converged = haveSigma && Math.Abs(nx - sigX) < 0.02 && Math.Abs(ny - sigY) < 0.02;
            sigX = nx; sigY = ny; haveSigma = true;
            if (converged) break;
        }
        double fwhmX = 2.355 * sigX, fwhmY = 2.355 * sigY;
        double fwhmMean = (fwhmX + fwhmY) / 2.0;
        if (fwhmMean < 0.3 || fwhmMean > 60)
            return Fail($"Unphysical FWHM ({fwhmMean:F1}px)");

        // ── 4. Aperture + local sky just outside it ─────────────────────────
        double aperR = apertureRadiusPx is > 0 ? apertureRadiusPx.Value : Math.Clamp(1.5 * fwhmMean, 3.0, 15.0);
        double rIn = aperR + 4, rOut = rIn + 6;
        if (xc - rOut < 1 || yc - rOut < 1 || xc + rOut > cols - 2 || yc + rOut > rows - 2)
            return Fail("Near image edge");
        var (bg, sd, nSky) = Annulus(image, xc, yc, rIn, rOut);
        if (nSky < 12) return Fail("Insufficient sky pixels");

        double flux = 0, peakAdu = 0, corePeak = 0;
        int nPix = 0;
        int e2 = (int)Math.Ceiling(aperR) + 1;
        int jx = (int)Math.Round(xc), jy = (int)Math.Round(yc);
        for (int dy = -e2; dy <= e2; dy++)
        {
            int ry = jy + dy; if (ry < 0 || ry >= rows) continue;
            for (int dx = -e2; dx <= e2; dx++)
            {
                int rx = jx + dx; if (rx < 0 || rx >= cols) continue;
                double r2 = (rx - xc) * (rx - xc) + (ry - yc) * (ry - yc);
                if (r2 > aperR * aperR) continue;
                double v = image[ry, rx];
                flux += v - bg;                          // unclipped
                nPix++;
                peakAdu = Math.Max(peakAdu, v);
                if (r2 <= 9) corePeak = Math.Max(corePeak, v);
            }
        }

        // Match EXOTIC's existing 90% overexposure rejection threshold.
        bool saturated = peakAdu > saturationAdu * 0.90;
        if (flux <= 0) return Fail("Non-positive aperture flux");

        // ── 5. SNR: photon noise + measured per-pixel sky noise + sky-level error ──
        double gain     = Math.Max(0.1, gainEPerAdu);
        double skyVar   = sd * sd;
        double noiseVar = flux / gain + nPix * skyVar + (double)nPix * nPix * skyVar / nSky;
        double snr      = noiseVar > 0 ? flux / Math.Sqrt(noiseVar) : 0;

        return new PsfResult(true, fwhmX, fwhmY, fwhmMean, saturated ? peakAdu : corePeak, snr, saturated);
    }

    // ── Field FWHM median (for outlier threshold) ─────────────────────────────

    /// <summary>
    /// Compute the median FWHM from a list of per-star PSF results.
    /// Excludes failures and saturated stars.
    /// </summary>
    public static double MedianFwhm(IEnumerable<PsfResult> results)
    {
        var fwhms = results
            .Where(r => r.Success && !r.Saturated && r.FwhmMean > 0)
            .Select(r => r.FwhmMean)
            .OrderBy(x => x)
            .ToList();

        if (fwhms.Count == 0) return 0;
        int mid = fwhms.Count / 2;
        return fwhms.Count % 2 == 0 ? (fwhms[mid - 1] + fwhms[mid]) / 2.0 : fwhms[mid];
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private static PsfResult Fail(string msg) =>
        new(false, 0, 0, 0, 0, 0, false, msg);
}
