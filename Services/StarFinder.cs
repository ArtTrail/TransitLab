using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace TransitLab.Services;

/// <summary>
/// Finds the stars in a frame for the StarFix Online Solver (#133): a port of the solver's own
/// Python finder (StarFix Online Solver <c>detect.py</c>), which the server was tuned with.
/// <list type="bullet">
/// <item>Background: astropy <c>sigma_clipped_stats(sample, sigma=3)</c> (5 iterations, median centre,
/// population std), on every Nth pixel in both axes for frames over 1 MP.</item>
/// <item>Detection: photutils 2.0.2 <c>DAOStarFinder(fwhm, threshold = 6 × std)</c> on data − median,
/// with its defaults (sharpness 0.2–1.0, roundness −1..1, ratio 1, sigma_radius 1.5).</item>
/// <item>The brightest 2000 by DAOStarFinder's flux, x/y rounded to 3 decimals and flux to 2.</item>
/// </list>
/// Pixel positions are 0-based, x along a row, y along a column, as numpy indexes the FITS image.
/// </summary>
public static class StarFinder
{
    public const int MaxStars = 2000;
    public const double ThresholdSigma = 6.0;
    private const long StatsMaxSamplePixels = 1_000_000;

    public readonly record struct Star(double X, double Y, double Flux);

    public readonly record struct Background(double Mean, double Median, double Std);

    // ── FWHM ladder (must match the server's fwhm_ladder exactly) ─────────────

    /// <summary>The server's pixel scale: 206265 × (XPIXSZ/1000) / FOCALLEN, or null without both.
    /// XPIXSZ is already the binned pixel size.</summary>
    public static double? PixelScaleArcsec(double? focalLengthMm, double? pixelSizeUm) =>
        focalLengthMm is { } f && pixelSizeUm is { } p && double.IsFinite(f) && double.IsFinite(p) && f > 0 && p > 0
            ? 206265.0 * (p / 1000.0) / f : null;

    /// <summary>The FWHM rungs the server tries, in order: base × 1.0, 1.3, 1.7, 2.2, with
    /// base = clamp(1.5″ / scale, 3, 20), or 6 when the scale isn't known.</summary>
    public static double[] FwhmLadder(double? focalLengthMm, double? pixelSizeUm)
    {
        double baseFwhm = PixelScaleArcsec(focalLengthMm, pixelSizeUm) is { } scale ? Math.Clamp(1.5 / scale, 3.0, 20.0) : 6.0;
        return [baseFwhm * 1.0, baseFwhm * 1.3, baseFwhm * 1.7, baseFwhm * 2.2];
    }

    /// <summary>A rung's star-list key: the FWHM with 3 decimals, "4.125".</summary>
    public static string Key(double fwhm) => fwhm.ToString("F3", CultureInfo.InvariantCulture);

    // ── Background ────────────────────────────────────────────────────────────

    /// <summary>Sigma-clipped mean, median and std of the background (astropy's sigma_clipped_stats with
    /// sigma 3, maxiters 5), on a regular every-Nth-pixel sample for frames over 1 MP.</summary>
    public static Background BackgroundStats(float[] pixels, int width, int height)
    {
        long size = (long)width * height;
        int stride = (int)Math.Ceiling(Math.Sqrt(size / (double)StatsMaxSamplePixels));
        if (stride < 1) stride = 1;
        var sample = new List<double>((int)Math.Min(size, StatsMaxSamplePixels + 2 * (width + height)));
        for (int y = 0; y < height; y += stride)
            for (int x = 0, row = y * width; x < width; x += stride)
            {
                double v = pixels[row + x];
                if (double.IsFinite(v)) sample.Add(v);
            }
        var sorted = sample.ToArray();
        Array.Sort(sorted);
        // Clipping by value keeps a contiguous run of the sorted values, so one sort serves every iteration.
        int lo = 0, hi = sorted.Length;   // [lo, hi)
        for (int iter = 0; iter < 5 && hi > lo; iter++)
        {
            double med = Median(sorted, lo, hi), std = Std(sorted, lo, hi);
            double min = med - std * 3.0, max = med + std * 3.0;
            int nlo = lo, nhi = hi;
            while (nlo < nhi && sorted[nlo] < min) nlo++;
            while (nhi > nlo && sorted[nhi - 1] > max) nhi--;
            bool changed = nlo != lo || nhi != hi;
            lo = nlo; hi = nhi;
            if (!changed) break;
        }
        if (hi <= lo) return new Background(double.NaN, double.NaN, double.NaN);
        return new Background(Mean(sorted, lo, hi), Median(sorted, lo, hi), Std(sorted, lo, hi));
    }

    private static double Median(double[] s, int lo, int hi)
    {
        int n = hi - lo;
        return n % 2 == 1 ? s[lo + n / 2] : (s[lo + n / 2 - 1] + s[lo + n / 2]) / 2.0;
    }

    private static double Mean(double[] s, int lo, int hi)
    {
        double sum = 0;
        for (int i = lo; i < hi; i++) sum += s[i];
        return sum / (hi - lo);
    }

    private static double Std(double[] s, int lo, int hi)
    {
        double mean = Mean(s, lo, hi), sum = 0;
        for (int i = lo; i < hi; i++) { double d = s[i] - mean; sum += d * d; }
        return Math.Sqrt(sum / (hi - lo));
    }

    // ── The DAOStarFinder kernel ──────────────────────────────────────────────

    /// <summary>photutils' _StarFinderKernel for a round Gaussian (ratio 1, theta 0), sigma_radius 1.5.</summary>
    internal sealed class Kernel
    {
        public readonly int Nx, Ny, Xc, Yc, NPixels;
        public readonly double XSigma, YSigma, RelErr;
        public readonly bool[] Mask;              // Ny × Nx
        public readonly double[] Data;            // the zero-sum convolution kernel, Ny × Nx
        public readonly double[] GaussUnmasked;   // exp(−g), Ny × Nx

        public Kernel(double fwhm)
        {
            const double fwhmToSigma = 0.42466090014400953;   // 1 / (2 √(2 ln 2)), astropy's gaussian_fwhm_to_sigma
            XSigma = fwhm * fwhmToSigma;
            YSigma = XSigma * 1.0;
            double xs2 = XSigma * XSigma, ys2 = YSigma * YSigma;
            double a = 1.0 / (2.0 * xs2) + 0.0 / (2.0 * ys2);   // cos(0)² and sin(0)², as photutils computes them
            double c = 0.0 / (2.0 * xs2) + 1.0 / (2.0 * ys2);
            double f = 1.5 * 1.5 / 2.0;
            double denom = a * c;
            Nx = 2 * (int)Math.Max(2, Math.Sqrt(c * f / denom)) + 1;
            Ny = 2 * (int)Math.Max(2, Math.Sqrt(a * f / denom)) + 1;
            Xc = Nx / 2; Yc = Ny / 2;
            Mask = new bool[Nx * Ny];
            GaussUnmasked = new double[Nx * Ny];
            double gsum = 0, g2sum = 0;
            for (int y = 0; y < Ny; y++)
                for (int x = 0; x < Nx; x++)
                {
                    int dx = x - Xc, dy = y - Yc;
                    double er = a * dx * dx + c * dy * dy;
                    bool m = er <= f || Math.Sqrt(dx * dx + dy * dy) <= 2.0;
                    int i = y * Nx + x;
                    Mask[i] = m;
                    GaussUnmasked[i] = Math.Exp(-er);
                    if (m) { NPixels++; gsum += GaussUnmasked[i]; g2sum += GaussUnmasked[i] * GaussUnmasked[i]; }
                }
            double d = g2sum - gsum * gsum / NPixels;
            RelErr = 1.0 / Math.Sqrt(d);
            Data = new double[Nx * Ny];
            for (int i = 0; i < Data.Length; i++)
                Data[i] = Mask[i] ? (GaussUnmasked[i] - gsum / NPixels) / d : 0.0;
        }
    }

    // ── Detection ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The stars of one FWHM rung, brightest first, at most <see cref="MaxStars"/>, rounded as the server
    /// expects. <paramref name="bg"/> is <see cref="BackgroundStats"/> of the same frame.
    /// </summary>
    public static List<Star> Detect(float[] pixels, int width, int height, double fwhm, Background bg, int maxStars = MaxStars)
    {
        var all = DetectAll(pixels, width, height, fwhm, bg);
        // detect.py: astropy's Table.sort("flux") then reverse(), brightest first
        all.Sort((p, q) => q.Flux.CompareTo(p.Flux));
        return all.Take(maxStars)
                  .Select(s => new Star(Math.Round(s.X, 3, MidpointRounding.ToEven), Math.Round(s.Y, 3, MidpointRounding.ToEven),
                                        Math.Round(s.Flux, 2, MidpointRounding.ToEven)))
                  .ToList();
    }

    /// <summary>DAOStarFinder(fwhm, threshold = 6σ) on data − median: every star that passes its filters, unsorted.</summary>
    internal static List<Star> DetectAll(float[] pixels, int width, int height, double fwhm, Background bg)
    {
        var k = new Kernel(fwhm);
        double median = bg.Median;
        double thresholdEff = ThresholdSigma * bg.Std * k.RelErr;
        int w = width, h = height;

        // Convolution with the zero-sum kernel (scipy.ndimage.convolve, mode constant 0). The kernel is
        // symmetric, so flipping it changes nothing. Only the kernel's non-zero taps are used.
        var taps = new List<(int Dy, int X0, int X1)>();   // per kernel row: the run of masked taps
        var rowWeights = new List<double[]>();
        for (int ky = 0; ky < k.Ny; ky++)
        {
            int x0 = -1, x1 = -1;
            for (int kx = 0; kx < k.Nx; kx++)
                if (k.Mask[ky * k.Nx + kx]) { if (x0 < 0) x0 = kx; x1 = kx; }
            if (x0 < 0) continue;
            taps.Add((ky - k.Yc, x0 - k.Xc, x1 - k.Xc));
            rowWeights.Add(Enumerable.Range(x0, x1 - x0 + 1).Select(kx => k.Data[ky * k.Nx + kx]).ToArray());
        }
        var conv = new double[(long)w * h];
        Parallel.For(0, h, y =>
        {
            var acc = new double[w];
            for (int t = 0; t < taps.Count; t++)
            {
                int sy = y + taps[t].Dy;
                if (sy < 0 || sy >= h) continue;
                int srow = sy * w, x0 = taps[t].X0;
                var wts = rowWeights[t];
                for (int j = 0; j < wts.Length; j++)
                {
                    double kw = wts[j];
                    if (kw == 0.0) continue;
                    int dx = x0 + j;
                    int from = Math.Max(0, -dx), to = Math.Min(w, w - dx);   // x with 0 ≤ x+dx < w
                    for (int x = from; x < to; x++)
                        acc[x] += kw * (pixels[srow + x + dx] - median);
                }
            }
            Array.Copy(acc, 0, conv, (long)y * w, w);
        });

        // Peaks: pixels above the threshold that equal the maximum of the kernel's footprint
        // (find_peaks with mode constant 0; a NaN neighbour counts as the image's lowest value).
        var footprint = new List<(int Dy, int Dx)>();
        for (int ky = 0; ky < k.Ny; ky++)
            for (int kx = 0; kx < k.Nx; kx++)
                if (k.Mask[ky * k.Nx + kx]) footprint.Add((ky - k.Yc, kx - k.Xc));
        var peakRows = new List<(int X, int Y)>[h];
        Parallel.For(0, h, y =>
        {
            List<(int, int)>? found = null;
            for (int x = 0; x < w; x++)
            {
                double v = conv[(long)y * w + x];
                if (!(v > thresholdEff)) continue;
                bool peak = true;
                foreach (var (dy, dx) in footprint)
                {
                    int yy = y + dy, xx = x + dx;
                    if (yy < 0 || yy >= h || xx < 0 || xx >= w) continue;   // the 0 outside is below v
                    if (conv[(long)yy * w + xx] > v) { peak = false; break; }
                }
                if (peak) (found ??= []).Add((x, y));
            }
            peakRows[y] = found!;
        });

        var stars = new List<Star>();
        var cut = new double[k.Ny * k.Nx];
        var cconv = new double[k.Ny * k.Nx];
        foreach (var row in peakRows)
        {
            if (row is null) continue;
            foreach (var (px, py) in row)
                if (Measure(pixels, conv, w, h, median, k, px, py, cut, cconv) is { } s) stars.Add(s);
        }
        return stars;
    }

    /// <summary>One peak's DAOFIND properties and filters (photutils' _DAOStarFinderCatalog), or null when
    /// it is rejected.</summary>
    private static Star? Measure(float[] pixels, double[] conv, int w, int h, double median, Kernel k, int px, int py,
                                 double[] cut, double[] cconv)
    {
        int nx = k.Nx, ny = k.Ny, xc = k.Xc, yc = k.Yc;
        // Cutouts of the data and of the convolved data, centred on the peak; 0 outside the image.
        for (int j = 0; j < ny; j++)
        {
            int sy = py + j - yc;
            for (int i = 0; i < nx; i++)
            {
                int sx = px + i - xc;
                bool inside = sy >= 0 && sy < h && sx >= 0 && sx < w;
                cut[j * nx + i] = inside ? pixels[(long)sy * w + sx] - median : 0.0;
                cconv[j * nx + i] = inside ? conv[(long)sy * w + sx] : 0.0;
            }
        }
        double dataPeak = cut[yc * nx + xc], convPeak = cconv[yc * nx + xc];

        // roundness1: from the four quadrants of the convolved cutout, the centre set to 0
        double q1 = 0, q2 = 0, q3 = 0, q4 = 0, sum4 = 0;
        for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                double v = j == yc && i == xc ? 0.0 : cconv[j * nx + i];
                sum4 += Math.Abs(v);
                if (j <= yc && i > xc) q1 += v;
                if (j < yc && i <= xc) q2 += v;
                if (j >= yc && i < xc) q3 += v;
                if (j > yc && i >= xc) q4 += v;
            }
        double roundness1 = 2.0 * (-q1 + q2 - q3 + q4) / sum4;

        // sharpness: the peak against the mean of the rest of the kernel's footprint
        double maskedSum = 0;
        for (int i = 0; i < cut.Length; i++) if (k.Mask[i]) maskedSum += cut[i];
        double dataMean = (maskedSum - dataPeak) / (k.NPixels - 1);
        double sharpness = (dataPeak - dataMean) / convPeak;

        var (dx, hx) = MarginalFit(k, cut, axis: 0);
        var (dy, hy) = MarginalFit(k, cut, axis: 1);
        double xcen = px + dx, ycen = py + dy;
        double roundness2 = 2.0 * (hx - hy) / (hx + hy);
        double flux = 0;
        for (int i = 0; i < cut.Length; i++) flux += cut[i];

        if (!(double.IsFinite(xcen) && double.IsFinite(ycen) && double.IsFinite(hx) && double.IsFinite(hy) &&
              double.IsFinite(sharpness) && double.IsFinite(roundness1) && double.IsFinite(roundness2) &&
              double.IsFinite(dataPeak) && double.IsFinite(flux)))
            return null;
        if (!(sharpness > 0.2 && sharpness < 1.0 && roundness1 > -1.0 && roundness1 < 1.0 && roundness2 > -1.0 && roundness2 < 1.0))
            return null;
        return new Star(xcen, ycen, flux);
    }

    /// <summary>photutils' daofind_marginal_fit: the centroid shift and Gaussian height along x (axis 0) or y (axis 1).</summary>
    private static (double D, double H) MarginalFit(Kernel k, double[] cut, int axis)
    {
        int nx = k.Nx, ny = k.Ny, xc = k.Xc, yc = k.Yc;
        int size = axis == 0 ? nx : ny, center = axis == 0 ? xc : yc;
        double sigma = axis == 0 ? k.XSigma : k.YSigma;
        // triangular weights, peaked in the middle and 1 at the edges
        double Xw(int i) => xc - Math.Abs(i - xc) + 1;
        double Yw(int j) => yc - Math.Abs(j - yc) + 1;

        double wtSum = 0, kernSum = 0, kern2Sum = 0, dkernDxSum = 0, dkernDx2Sum = 0, kernDkernDxSum = 0;
        double dataSum = 0, dataKernSum = 0, dataDkernDxSum = 0, dataDxSum = 0;
        for (int n = 0; n < size; n++)
        {
            double wt = axis == 0 ? Xw(n) : Yw(n);
            double kern1d = 0, data1d = 0;
            if (axis == 0)
                for (int j = 0; j < ny; j++) { kern1d += k.GaussUnmasked[j * nx + n] * Yw(j); data1d += cut[j * nx + n] * Yw(j); }
            else
                for (int i = 0; i < nx; i++) { kern1d += k.GaussUnmasked[n * nx + i] * Xw(i); data1d += cut[n * nx + i] * Xw(i); }
            double dxv = center - n;                               // dx = center − arange(size), both axes
            double dxx = axis == 0 ? center - n : n - center;     // the sign differs for y
            double dkern = kern1d * dxv;
            wtSum += wt;
            kernSum += kern1d * wt;
            kern2Sum += kern1d * kern1d * wt;
            dkernDxSum += dkern * wt;
            dkernDx2Sum += dkern * dkern * wt;
            kernDkernDxSum += kern1d * dkern * wt;
            dataSum += data1d * wt;
            dataKernSum += data1d * kern1d * wt;
            dataDkernDxSum += data1d * dkern * wt;
            dataDxSum += data1d * dxx * wt;
        }
        double hxNumer = dataKernSum - dataSum * kernSum / wtSum;
        double hxDenom = kern2Sum - kernSum * kernSum / wtSum;
        bool rejected = hxNumer <= 0.0 || hxDenom <= 0.0;
        double hx = hxNumer / hxDenom;
        double d = (kernDkernDxSum - (dataDkernDxSum - dkernDxSum * dataSum)) / (hx * dkernDx2Sum / (sigma * sigma));
        double d2 = dataDxSum / dataSum;
        double hsize = size / 2.0;
        if (Math.Abs(d) > hsize) d = dataSum == 0.0 ? 0.0 : d2;
        if (Math.Abs(d) > hsize) d = 0.0;
        return rejected ? (double.NaN, double.NaN) : (d, hx);
    }
}
