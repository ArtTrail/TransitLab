using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace TransitLab.Services;

/// <summary>
/// Decodes Rice/GZIP tile-compressed FITS images (.fz) per the FITS Tile Compression
/// Convention, as implemented by CFITSIO (imcompress.c / ricecomp.c). Supports RICE_1, GZIP_1
/// and GZIP_2 tiles with BITPIX 8/16/32/-32/-64, integer frames and quantized float frames
/// (NO_DITHER, SUBTRACTIVE_DITHER_1, SUBTRACTIVE_DITHER_2), ZBLANK nulls (read as NaN, as
/// astropy does) and GZIP_COMPRESSED_DATA fallback tiles.
/// HCOMPRESS_1 and PLIO_1 are deliberately not supported (issue #97, decided 2026-12-19):
/// Decode throws a NotSupportedException whose message says so in plain words.
/// </summary>
public static class FitsCompressionService
{
    /// <summary>The compression types TransitLab reads.</summary>
    public static readonly string[] SupportedTypes = ["RICE_1", "GZIP_1", "GZIP_2"];

    /// <summary>
    /// How a compression type is named to the user. RICE_1 carries the "NASA-preferred" label
    /// wherever it is shown (issue #97).
    /// </summary>
    public static string Describe(string cmpType) => cmpType.Trim().ToUpperInvariant() switch
    {
        "RICE_1" or "RICE_ONE" => "RICE_1 (NASA-preferred: HEASARC's recommended standard, fpack default)",
        "GZIP_1"               => "GZIP_1",
        "GZIP_2"               => "GZIP_2 (byte-shuffled GZIP)",
        "HCOMPRESS_1"          => "HCOMPRESS_1 (not supported)",
        "PLIO_1"               => "PLIO_1 (not supported)",
        var t                  => t.Length > 0 ? $"{t} (not supported)" : "unknown compression",
    };

    private static bool IsSupportedType(string cmpType) => cmpType is "RICE_1" or "RICE_ONE" or "GZIP_1" or "GZIP_2";

    /// <summary>Thrown for a .fz file compressed with a type TransitLab does not read.</summary>
    public sealed class UnsupportedCompressionException(string message, string compressionType)
        : NotSupportedException(message)
    {
        public string CompressionType { get; } = compressionType;

        /// <summary>One line for a status bar, e.g. "HCOMPRESS compression is not supported (use RICE_1, GZIP_1 or GZIP_2)".</summary>
        public string ShortMessage => (CompressionType switch
        {
            "HCOMPRESS_1" => "HCOMPRESS compression is not supported",
            "PLIO_1"      => "PLIO compression is not supported",
            ""            => "unknown .fz compression",
            var t         => $"{t} compression is not supported",
        }) + " (use RICE_1, GZIP_1 or GZIP_2)";
    }

    /// <summary>The plain-words message for a compression type TransitLab does not read.</summary>
    public static string UnsupportedMessage(string fileName, string cmpType)
    {
        string what = cmpType switch
        {
            "HCOMPRESS_1" => "HCOMPRESS compression is not supported",
            "PLIO_1"      => "PLIO compression is not supported",
            ""            => "its compression type (ZCMPTYPE) is missing, so it can't be read",
            _             => $"{cmpType} compression is not supported",
        };
        return $"{fileName}: {what}. TransitLab reads .fz files compressed with " +
               "RICE_1 (NASA-preferred: HEASARC's recommended standard, fpack default), GZIP_1 or GZIP_2 " +
               "— in NINA's file settings these are RICE, GZIP1 and GZIP2. " +
               "Uncompress the file (for example with funpack) or save it again with one of those.";
    }

    /// <summary>
    /// The ZCMPTYPE of a tile-compressed file, upper-case ("" if it has none), or null if the
    /// file is not tile-compressed.
    /// </summary>
    public static string? CompressionType(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var kv = FitsHeaderService.ReadHeaderBlock(fs);
        if (!(kv.TryGetValue("NAXIS", out var naxis) && naxis == "0" &&
              kv.TryGetValue("EXTEND", out var ext) && ext == "T"))
            return null;
        var extKv = FitsHeaderService.ReadHeaderBlock(fs);
        if (!(extKv.TryGetValue("XTENSION", out var xt) && xt == "BINTABLE" &&
              extKv.TryGetValue("ZIMAGE", out var zi) && zi == "T"))
            return null;
        return extKv.GetValueOrDefault("ZCMPTYPE", "").Trim().ToUpperInvariant();
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>True if the file's primary HDU is an empty shell fronting a compressed-image extension.</summary>
    public static bool IsCompressed(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var kv = FitsHeaderService.ReadHeaderBlock(fs);
        if (!(kv.TryGetValue("NAXIS", out var naxis) && naxis == "0" &&
              kv.TryGetValue("EXTEND", out var ext) && ext == "T"))
            return false;

        var extKv = FitsHeaderService.ReadHeaderBlock(fs);
        return extKv.TryGetValue("XTENSION", out var xt) && xt == "BINTABLE" &&
               extKv.TryGetValue("ZIMAGE", out var zi) && zi == "T";
    }

    /// <summary>Decode a Rice/GZIP tile-compressed FITS image into a flat row-major float array.</summary>
    public static FitsImageService.FitsImage Decode(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        FitsHeaderService.ReadHeaderBlock(fs);              // primary HDU (empty shell)
        long extHeaderStart = fs.Position;
        var kv = FitsHeaderService.ReadHeaderBlock(fs);      // BINTABLE extension header
        long tableStart = fs.Position;

        if (!(kv.TryGetValue("XTENSION", out var xt) && xt == "BINTABLE" &&
              kv.TryGetValue("ZIMAGE", out var zi) && zi == "T"))
            throw new InvalidDataException("Not a Rice/GZIP tile-compressed FITS image.");

        int width  = GetInt(kv, "ZNAXIS1");
        int height = GetInt(kv, "ZNAXIS2");
        int zbitpix = GetInt(kv, "ZBITPIX");
        int tileW  = GetIntOr(kv, "ZTILE1", width);
        int tileH  = GetIntOr(kv, "ZTILE2", 1);
        string cmpType = kv.GetValueOrDefault("ZCMPTYPE", "").Trim().ToUpperInvariant();
        if (!IsSupportedType(cmpType))
            throw new UnsupportedCompressionException(UnsupportedMessage(Path.GetFileName(path), cmpType), cmpType);
        string quantiz = kv.GetValueOrDefault("ZQUANTIZ", "").Trim().ToUpperInvariant();
        int ditherSeed = kv.TryGetValue("ZDITHER0", out var dz) && int.TryParse(dz, out var dzv) ? dzv : 1;

        int blockSize = 32, riceBytePix = zbitpix == 0 ? 4 : Math.Max(1, Math.Min(4, Math.Abs(zbitpix) / 8));
        for (int n = 1; kv.TryGetValue($"ZNAME{n}", out var zname); n++)
        {
            if (!kv.TryGetValue($"ZVAL{n}", out var zval) || !int.TryParse(zval, out var zvalInt)) continue;
            if (zname.Trim() == "BLOCKSIZE") blockSize = zvalInt;
            else if (zname.Trim() == "BYTEPIX") riceBytePix = zvalInt;
        }

        double globalBscale = kv.TryGetValue("BSCALE", out var gbs) && NumericParseService.TryParse(gbs, out var gbsv) ? gbsv : 1.0;
        double globalBzero  = kv.TryGetValue("BZERO",  out var gbz) && NumericParseService.TryParse(gbz, out var gbzv) ? gbzv : 0.0;

        int tfields = GetInt(kv, "TFIELDS");
        int rowWidth = GetInt(kv, "NAXIS1");
        int numRows  = GetInt(kv, "NAXIS2");
        long pcount  = kv.TryGetValue("PCOUNT", out var pc) && long.TryParse(pc, out var pcv) ? pcv : 0;
        long theap   = kv.TryGetValue("THEAP", out var th) && long.TryParse(th, out var thv) ? thv : (long)rowWidth * numRows;

        var columns = new List<(string Name, char Type, int Repeat, int ByteWidth, int Offset)>();
        int runningOffset = 0;
        for (int f = 1; f <= tfields; f++)
        {
            string name  = kv.GetValueOrDefault($"TTYPE{f}", "").Trim();
            string tform = kv.GetValueOrDefault($"TFORM{f}", "").Trim();
            var (type, repeat, byteWidth) = ParseTform(tform);
            columns.Add((name, type, repeat, byteWidth, runningOffset));
            runningOffset += byteWidth;
        }

        int compIdx  = FindColumn(columns, "COMPRESSED_DATA");
        int gzipIdx  = FindColumn(columns, "GZIP_COMPRESSED_DATA");
        int zscaleIdx = FindColumn(columns, "ZSCALE");
        int zzeroIdx  = FindColumn(columns, "ZZERO");
        int zblankIdx = FindColumn(columns, "ZBLANK");

        if (compIdx < 0 && gzipIdx < 0)
            throw new InvalidDataException("Compressed FITS extension has no COMPRESSED_DATA column.");

        long heapStart = tableStart + theap;
        var pixels = new float[(long)width * height];

        int numTilesX = (width  + tileW - 1) / tileW;
        int numTilesY = (height + tileH - 1) / tileH;
        var rowBuf = new byte[rowWidth];

        bool isFloat = zbitpix < 0;
        bool dither  = quantiz.StartsWith("SUBTRACTIVE_DITHER", StringComparison.Ordinal);
        bool dither2 = quantiz == "SUBTRACTIVE_DITHER_2";

        // Issue #97: a float frame is quantized when it carries ZSCALE (a column or a keyword) —
        // that, not ZQUANTIZ, is how CFITSIO tells. astropy writes lossless float tiles with
        // ZQUANTIZ = 'NO_DITHER' and no ZSCALE; CFITSIO's NO_DITHER quantized floats have ZSCALE.
        // Before 3.0.0 a NO_DITHER quantized frame was read as raw floats (wrong values).
        double? zscaleKey = kv.TryGetValue("ZSCALE", out var zsk) && NumericParseService.TryParse(zsk, out var zskv) ? zskv : null;
        double? zzeroKey  = kv.TryGetValue("ZZERO",  out var zzk) && NumericParseService.TryParse(zzk, out var zzkv) ? zzkv : null;
        bool quantized = isFloat && (zscaleIdx >= 0 || zscaleKey is not null);

        // Nulls in quantized floats (CFITSIO writes NaN pixels as ZBLANK); read back as NaN.
        int? zblankKey = kv.TryGetValue("ZBLANK", out var zbk) && int.TryParse(zbk, out var zbkv) ? zbkv : null;
        if (isFloat && zblankKey is null && kv.TryGetValue("BLANK", out var bk) && int.TryParse(bk, out var bkv)) zblankKey = bkv;

        for (int row = 1; row <= numRows; row++)
        {
            fs.Seek(tableStart + (long)(row - 1) * rowWidth, SeekOrigin.Begin);
            fs.ReadExactly(rowBuf, 0, rowWidth);

            // Integer frames: the image's own BZERO/BSCALE. Quantized floats: ZSCALE/ZZERO.
            double scale = globalBscale, zero = globalBzero;
            if (quantized)
            {
                scale = zscaleIdx >= 0 ? ReadDouble(rowBuf, columns[zscaleIdx].Offset) : zscaleKey ?? 1.0;
                zero  = zzeroIdx  >= 0 ? ReadDouble(rowBuf, columns[zzeroIdx].Offset)  : zzeroKey  ?? 0.0;
            }
            int? zblank = zblankIdx >= 0 ? ReadInt32BE(rowBuf, columns[zblankIdx].Offset) : zblankKey;

            int tileIndex = row - 1;
            int tx = tileIndex % numTilesX;
            int ty = tileIndex / numTilesX;
            int x0 = tx * tileW, y0 = ty * tileH;
            int tw = Math.Min(tileW, width  - x0);
            int th2 = Math.Min(tileH, height - y0);
            int tileLen = tw * th2;

            float[] tileValues = DecodeTile(
                fs, rowBuf, columns, compIdx, gzipIdx, tileLen,
                cmpType, blockSize, riceBytePix, zbitpix, isFloat, quantized, dither, dither2,
                scale, zero, zblank, row, ditherSeed, heapStart);

            // Copy tile (row-major within tile) into the full image buffer.
            for (int ry = 0; ry < th2; ry++)
            {
                long destRowStart = (long)(y0 + ry) * width + x0;
                Array.Copy(tileValues, ry * tw, pixels, destRowStart, tw);
            }
        }

        return new FitsImageService.FitsImage(pixels, width, height);
    }

    // ── Uncompressed copy (for tools that can't read .fz) ─────────────────────

    // Cards that describe the compression table, not the image (FITS Tile Compression Convention).
    private static readonly HashSet<string> TableOnlyKeywords = new(StringComparer.Ordinal)
    {
        "XTENSION", "BITPIX", "NAXIS", "PCOUNT", "GCOUNT", "TFIELDS", "THEAP", "EXTNAME", "EXTVER",
        "ZIMAGE", "ZCMPTYPE", "ZBITPIX", "ZNAXIS", "ZQUANTIZ", "ZDITHER0", "ZSIMPLE", "ZEXTEND", "ZTENSION",
        "ZPCOUNT", "ZGCOUNT", "ZHECKSUM", "ZDATASUM", "ZBLANK", "ZSCALE", "ZZERO", "ZBLOCKED", "ZMASKCMP",
        "CHECKSUM", "DATASUM", "END",
    };

    private static readonly string[] TableOnlyPrefixes =
        ["TTYPE", "TFORM", "TUNIT", "TDIM", "TSCAL", "TZERO", "TNULL", "TDISP", "ZNAXIS", "ZTILE", "ZNAME", "ZVAL", "NAXIS"];

    private static bool IsTableOnlyCard(string kw, bool isFloat)
    {
        if (TableOnlyKeywords.Contains(kw)) return true;
        if (isFloat && kw is "BLANK" or "BZERO" or "BSCALE") return true;   // floats are written as physical values
        foreach (var p in TableOnlyPrefixes)
            if (kw.Length > p.Length && kw.StartsWith(p, StringComparison.Ordinal) &&
                kw.AsSpan(p.Length).IndexOfAnyExceptInRange('0', '9') < 0)
                return true;
        return false;
    }

    /// <summary>
    /// Writes the image of a tile-compressed file as an ordinary uncompressed FITS file, with
    /// every header card of the image (observation keywords, any WCS) kept. Integer images keep
    /// their BITPIX and BZERO/BSCALE, so the pixel values are exact; float images are written
    /// as BITPIX -32. Used for plate solvers that can't read .fz (ASTAP) or that upload the
    /// file to a web service (Astrometry.net, NextAstro). Throws NotSupportedException with a
    /// plain-words message for HCOMPRESS/PLIO.
    /// </summary>
    public static void WriteUncompressedCopy(string fzPath, string destPath)
    {
        var img = Decode(fzPath);

        List<string> imageCards = [];
        Dictionary<string, string> kv;
        using (var fs = new FileStream(fzPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            FitsHeaderService.ReadHeaderBlock(fs);
            long extStart = fs.Position;
            kv = FitsHeaderService.ReadHeaderBlock(fs);
            int zbitpix0 = GetInt(kv, "ZBITPIX");
            fs.Seek(extStart, SeekOrigin.Begin);
            var rec = new byte[80];
            while (fs.Read(rec, 0, 80) == 80)
            {
                var card = System.Text.Encoding.ASCII.GetString(rec);
                var kw = card[..8].TrimEnd();
                if (kw == "END") break;
                if (kw.Length == 0 && card.Trim().Length == 0) continue;
                if (!IsTableOnlyCard(kw, zbitpix0 < 0)) imageCards.Add(card);
            }
        }

        int zbitpix = GetInt(kv, "ZBITPIX");
        int bitpix  = zbitpix > 0 ? zbitpix : -32;
        double bzero  = zbitpix > 0 && kv.TryGetValue("BZERO",  out var bz) && NumericParseService.TryParse(bz, out var bzv) ? bzv : 0.0;
        double bscale = zbitpix > 0 && kv.TryGetValue("BSCALE", out var bs) && NumericParseService.TryParse(bs, out var bsv) ? bsv : 1.0;

        static string Card(string kw, string value) => $"{kw,-8}= {value,20}".PadRight(80);
        var header = new List<string>
        {
            Card("SIMPLE", "T"),
            Card("BITPIX", bitpix.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Card("NAXIS", "2"),
            Card("NAXIS1", img.Width.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            Card("NAXIS2", img.Height.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        header.AddRange(imageCards);
        header.Add("END".PadRight(80));

        using var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write);
        var headerBytes = System.Text.Encoding.ASCII.GetBytes(string.Concat(header));
        outFs.Write(headerBytes);
        WritePadding(outFs, headerBytes.Length, 0x20);

        int bpp = Math.Abs(bitpix) / 8;
        var buf = new byte[img.Width * bpp];
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                float v = img.Pixels[(long)y * img.Width + x];
                int o = x * bpp;
                if (bitpix == -32)
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(buf.AsSpan(o, 4), v);
                    continue;
                }
                long raw = (long)Math.Round((v - bzero) / bscale);
                switch (bitpix)
                {
                    case 8:  buf[o] = (byte)Math.Clamp(raw, 0, 255); break;
                    case 16: System.Buffers.Binary.BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(o, 2), (short)Math.Clamp(raw, short.MinValue, short.MaxValue)); break;
                    default: System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(o, 4), (int)Math.Clamp(raw, int.MinValue, int.MaxValue)); break;
                }
            }
            outFs.Write(buf);
        }
        WritePadding(outFs, (long)img.Width * img.Height * bpp, 0x00);
    }

    private static void WritePadding(Stream s, long written, byte fill)
    {
        int pad = (int)((2880 - written % 2880) % 2880);
        if (pad == 0) return;
        var p = new byte[pad];
        if (fill != 0) Array.Fill(p, fill);
        s.Write(p);
    }

    // ── Tile decode ───────────────────────────────────────────────────────────

    private static float[] DecodeTile(
        FileStream fs, byte[] rowBuf,
        List<(string Name, char Type, int Repeat, int ByteWidth, int Offset)> columns,
        int compIdx, int gzipIdx, int tileLen,
        string cmpType, int blockSize, int riceBytePix, int zbitpix,
        bool isFloat, bool quantized, bool dither, bool dither2,
        double scale, double zero, int? zblank, int row, int ditherSeed, long heapStart)
    {
        byte[]? compBytes = null;

        if (compIdx >= 0)
        {
            var (count, offset) = ReadDescriptor(rowBuf, columns[compIdx].Offset, columns[compIdx].Type);
            if (count > 0)
                compBytes = ReadHeapBytes(fs, heapStart, offset, count);
        }
        if (compBytes == null && gzipIdx >= 0)
        {
            var (count, offset) = ReadDescriptor(rowBuf, columns[gzipIdx].Offset, columns[gzipIdx].Type);
            if (count > 0)
            {
                // A tile CFITSIO could not compress the normal way: its native pixels gzipped
                // as-is. For a float image these are raw big-endian floats even when the other
                // tiles are quantized (issue #97: before 3.0.0 a dithered frame's fallback tile
                // was read as integers).
                var native = Gunzip(ReadHeapBytes(fs, heapStart, offset, count));
                return isFloat
                    ? ScaleLosslessFloats(BytesToFloats(native, zbitpix, tileLen), scale, zero, quantized)
                    : LinearScale(BytesToInts(native, zbitpix, tileLen), scale, zero);
            }
        }

        if (compBytes == null)
        {
            // Fully degenerate tile (no data in either column) — treat as all-zero.
            return new float[tileLen];
        }

        int[] intData;
        if (cmpType is "RICE_1" or "RICE_ONE")
        {
            intData = RiceDecompress(compBytes, tileLen, blockSize, riceBytePix);
        }
        else
        {
            // GZIP_1 / GZIP_2 (anything else was refused in Decode).
            var raw = Gunzip(compBytes);
            // GZIP_2 byte-shuffles the tile before compressing (all most-significant bytes first,
            // then the next, …); undo that before reading the values (CFITSIO unshuffle).
            if (cmpType == "GZIP_2")
            {
                int elem = isFloat && !quantized ? Math.Abs(zbitpix) / 8 : Math.Abs(QuantizedBitpix(isFloat, zbitpix)) / 8;
                raw = Unshuffle(raw, elem, tileLen);
            }
            if (isFloat && !quantized)
                return ScaleLosslessFloats(BytesToFloats(raw, zbitpix, tileLen), scale, zero, quantized);
            intData = BytesToInts(raw, QuantizedBitpix(isFloat, zbitpix), tileLen);
        }

        return isFloat
            ? Unquantize(intData, scale, zero, zblank, row, ditherSeed, dither, dither2)
            : LinearScale(intData, scale, zero);
    }

    /// <summary>Lossless float tiles: apply the image's BSCALE/BZERO if it has any (as astropy does).</summary>
    private static float[] ScaleLosslessFloats(float[] values, double scale, double zero, bool quantized)
    {
        if (quantized || (scale == 1.0 && zero == 0.0)) return values;
        for (int i = 0; i < values.Length; i++) values[i] = (float)(zero + scale * values[i]);
        return values;
    }

    // ── RICE_1 decompression (ported from CFITSIO ricecomp.c, public domain / NASA GSFC) ──

    private static readonly int[] NonzeroCount = BuildNonzeroCountTable();

    private static int[] BuildNonzeroCountTable()
    {
        var t = new int[256];
        for (int i = 1; i < 256; i++)
        {
            int bits = 0, v = i;
            while (v > 0) { bits++; v >>= 1; }
            t[i] = bits;
        }
        return t;
    }

    private static int[] RiceDecompress(byte[] c, int nx, int nblock, int pixelBytes)
    {
        (int fsbits, int fsmax) = pixelBytes switch
        {
            1 => (3, 6),
            2 => (4, 14),
            _ => (5, 25),
        };
        int bbits = 1 << fsbits;
        uint outMask = pixelBytes switch { 1 => 0xFFu, 2 => 0xFFFFu, _ => 0xFFFFFFFFu };

        var array = new uint[nx];
        if (nx == 0) return [];

        int p = 0;
        uint lastpix = 0;
        for (int k = 0; k < pixelBytes; k++) lastpix = (lastpix << 8) | c[p++];

        uint b = c[p++];
        int nbits = 8;
        int i = 0;
        while (i < nx)
        {
            nbits -= fsbits;
            while (nbits < 0) { b = (b << 8) | c[p++]; nbits += 8; }
            int fs = (int)(b >> nbits) - 1;
            b &= (uint)((1 << nbits) - 1);
            int imax = Math.Min(i + nblock, nx);

            if (fs < 0)
            {
                for (; i < imax; i++) array[i] = lastpix;
            }
            else if (fs == fsmax)
            {
                for (; i < imax; i++)
                {
                    int k = bbits - nbits;
                    uint diff = k >= 32 ? 0 : b << k;   // C# masks shift counts to 5 bits
                    for (k -= 8; k >= 0; k -= 8)
                    {
                        b = c[p++];
                        diff |= b << k;
                    }
                    if (nbits > 0)
                    {
                        b = c[p++];
                        diff |= b >> (-k);
                        b &= (uint)((1 << nbits) - 1);
                    }
                    else
                    {
                        b = 0;
                    }
                    diff = (diff & 1) == 0 ? diff >> 1 : ~(diff >> 1);
                    array[i] = (diff + lastpix) & outMask;
                    lastpix = array[i];
                }
            }
            else
            {
                for (; i < imax; i++)
                {
                    while (b == 0) { nbits += 8; b = c[p++]; }
                    int nzero = nbits - NonzeroCount[b];
                    nbits -= nzero + 1;
                    b ^= (uint)(1 << nbits);
                    nbits -= fs;
                    while (nbits < 0) { b = (b << 8) | c[p++]; nbits += 8; }
                    uint diff = ((uint)nzero << fs) | (b >> nbits);
                    b &= (uint)((1 << nbits) - 1);
                    diff = (diff & 1) == 0 ? diff >> 1 : ~(diff >> 1);
                    array[i] = (diff + lastpix) & outMask;
                    lastpix = array[i];
                }
            }
        }

        // Issue #84: sign-extend to the tile's native type, as CFITSIO's fits_rdecomp_short does
        // (short output). Before 2.10.4, 16-bit values were returned unsigned (0..65535), so a
        // BITPIX 16 frame with BZERO = 32768 (the usual unsigned-16 camera convention) came out
        // 65536 too high on every pixel stored as a negative short — i.e. almost all of them.
        // 8-bit stays unsigned (FITS BITPIX 8 is unsigned bytes); 32-bit casts as before.
        var result = new int[nx];
        if (pixelBytes == 2)
            for (int j = 0; j < nx; j++) result[j] = unchecked((short)array[j]);
        else
            for (int j = 0; j < nx; j++) result[j] = unchecked((int)array[j]);
        return result;
    }

    // ── Float unquantization (ported from CFITSIO imcompress.c unquantize_i4r4, public domain / NASA GSFC) ──

    private const int NRandom = 10000;
    private const int ZeroValue = -2147483646;
    private static float[]? _randValues;

    private static float[] RandValues()
    {
        if (_randValues != null) return _randValues;
        var vals = new float[NRandom];
        double a = 16807.0, m = 2147483647.0, seed = 1.0;
        for (int i = 0; i < NRandom; i++)
        {
            double temp = a * seed;
            seed = temp - m * (int)(temp / m);
            vals[i] = (float)(seed / m);
        }
        _randValues = vals;
        return vals;
    }

    private static float[] Unquantize(int[] input, double scale, double zero, int? zblank,
                                      int row, int ditherSeed, bool dither, bool dither2)
    {
        var rv = RandValues();
        int iseed = (int)(((long)row + ditherSeed - 2) % NRandom);
        if (iseed < 0) iseed += NRandom;
        int nextrand = (int)(rv[iseed] * 500);

        var output = new float[input.Length];
        for (int ii = 0; ii < input.Length; ii++)
        {
            int v = input[ii];
            if (zblank is int nb && v == nb)
                output[ii] = float.NaN;                       // issue #97: null pixel
            else if (dither2 && v == ZeroValue)
                output[ii] = 0f;
            else if (dither)
                // Issue #84: subtract in DOUBLE, as CFITSIO does ((double)input[ii] - rand + 0.5).
                // Before 2.10.4 this was int - float in single precision: exact for small quantized
                // values (SUBTRACTIVE_DITHER_1), but SUBTRACTIVE_DITHER_2 stores values near -2^31
                // (offset by a large ZZERO), where float spacing is 128-256 — decoded pixels were
                // off by up to ~60 ADU (measured against astropy).
                output[ii] = (float)(((double)v - rv[nextrand] + 0.5) * scale + zero);
            else
                output[ii] = (float)(v * scale + zero);       // issue #97: NO_DITHER quantized

            if (!dither) continue;                            // the random sequence is for dithering only
            nextrand++;
            if (nextrand == NRandom)
            {
                iseed++;
                if (iseed == NRandom) iseed = 0;
                nextrand = (int)(rv[iseed] * 500);
            }
        }
        return output;
    }

    private static float[] LinearScale(int[] input, double scale, double zero)
    {
        var output = new float[input.Length];
        for (int i = 0; i < input.Length; i++)
            output[i] = (float)(scale * input[i] + zero);
        return output;
    }

    // ── BINTABLE / heap helpers ───────────────────────────────────────────────

    private static (char Type, int Repeat, int ByteWidth) ParseTform(string tform)
    {
        int i = 0;
        while (i < tform.Length && char.IsDigit(tform[i])) i++;
        int repeat = i > 0 ? int.Parse(tform[..i]) : 1;
        char type = i < tform.Length ? tform[i] : 'B';
        int unitBytes = type switch
        {
            'L' or 'A' or 'B' => 1,
            'I' => 2,
            'J' or 'E' or 'P' => 4,
            'K' or 'D' or 'Q' => 8,
            'C' => 8,
            'M' => 16,
            _ => 1,
        };
        // 'P'/'Q' are (count,offset) descriptor pairs — always one 8-byte (P) or 16-byte (Q)
        // structure regardless of the leading digit (which historically documents the
        // max array length of the pointed-to heap data, e.g. "1PB(2247)").
        if (type is 'P' or 'Q') return (type, 1, type == 'P' ? 8 : 16);
        return (type, repeat, unitBytes * repeat);
    }

    private static int FindColumn(List<(string Name, char Type, int Repeat, int ByteWidth, int Offset)> columns, string name)
    {
        for (int i = 0; i < columns.Count; i++)
            if (string.Equals(columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    private static (int Count, long Offset) ReadDescriptor(byte[] row, int offset, char type)
    {
        if (type == 'Q')
        {
            long count      = ReadInt64BE(row, offset);
            long heapOffset = ReadInt64BE(row, offset + 8);
            return ((int)count, heapOffset);
        }
        int count32 = (row[offset] << 24) | (row[offset + 1] << 16) | (row[offset + 2] << 8) | row[offset + 3];
        int heapOffset32 = (row[offset + 4] << 24) | (row[offset + 5] << 16) | (row[offset + 6] << 8) | row[offset + 7];
        return (count32, heapOffset32);
    }

    private static long ReadInt64BE(byte[] row, int offset)
    {
        long v = 0;
        for (int i = 0; i < 8; i++) v = (v << 8) | row[offset + i];
        return v;
    }

    private static int ReadInt32BE(byte[] row, int offset) =>
        (row[offset] << 24) | (row[offset + 1] << 16) | (row[offset + 2] << 8) | row[offset + 3];

    private static double ReadDouble(byte[] row, int offset)
    {
        Span<byte> b = stackalloc byte[8];
        for (int i = 0; i < 8; i++) b[i] = row[offset + 7 - i];
        return BitConverter.ToDouble(b);
    }

    private static byte[] ReadHeapBytes(FileStream fs, long heapStart, long offset, int count)
    {
        var buf = new byte[count];
        fs.Seek(heapStart + offset, SeekOrigin.Begin);
        fs.ReadExactly(buf, 0, count);
        return buf;
    }

    private static byte[] Gunzip(byte[] compressed)
    {
        using var src = new MemoryStream(compressed);
        using var gz  = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    // Quantized (lossy) float tiles store their values as 32-bit integers, whatever the image's
    // float BITPIX (-32 or -64). Before 2.10.4 the GZIP path read them with the float BITPIX,
    // which BytesToInts doesn't handle, so every GZIP-compressed float frame decoded as all zeros.
    private static int QuantizedBitpix(bool isFloat, int zbitpix) => isFloat ? 32 : zbitpix;

    private static byte[] Unshuffle(byte[] raw, int elemBytes, int count)
    {
        if (elemBytes <= 1) return raw;
        var outBytes = new byte[raw.Length];
        int n = Math.Min(count, raw.Length / elemBytes);
        for (int b = 0; b < elemBytes; b++)
            for (int i = 0; i < n; i++)
                outBytes[i * elemBytes + b] = raw[b * n + i];
        return outBytes;
    }

    private static int[] BytesToInts(byte[] raw, int bitpix, int count)
    {
        var result = new int[count];
        int bpp = Math.Abs(bitpix) / 8;
        for (int i = 0; i < count; i++)
        {
            int o = i * bpp;
            result[i] = bitpix switch
            {
                8  => raw[o],
                16 => (short)((raw[o] << 8) | raw[o + 1]),
                32 => (raw[o] << 24) | (raw[o + 1] << 16) | (raw[o + 2] << 8) | raw[o + 3],
                _  => 0,
            };
        }
        return result;
    }

    private static float[] BytesToFloats(byte[] raw, int bitpix, int count)
    {
        var result = new float[count];
        int bpp = Math.Abs(bitpix) / 8;
        Span<byte> b8 = stackalloc byte[8];

        for (int i = 0; i < count; i++)
        {
            int o = i * bpp;
            if (bitpix == -32)
            {
                var b4 = b8[..4];
                for (int k = 0; k < 4; k++) b4[k] = raw[o + 3 - k];
                result[i] = BitConverter.ToSingle(b4);
            }
            else if (bitpix == -64)
            {
                for (int k = 0; k < 8; k++) b8[k] = raw[o + 7 - k];
                result[i] = (float)BitConverter.ToDouble(b8);
            }
        }
        return result;
    }

    // ── Header parsing helpers ────────────────────────────────────────────────

    private static int GetInt(Dictionary<string, string> kv, string key) =>
        kv.TryGetValue(key, out var v) && int.TryParse(v, out var i) ? i : 0;

    private static int GetIntOr(Dictionary<string, string> kv, string key, int fallback) =>
        kv.TryGetValue(key, out var v) && int.TryParse(v, out var i) ? i : fallback;
}
