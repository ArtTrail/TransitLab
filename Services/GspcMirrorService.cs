using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Parquet;
using Parquet.Schema;

namespace TransitLab.Services;

/// <summary>
/// Gaia GSPC synthetic photometry (DR4 and DR3) from the ArtTrail Gaia mirror. Issue #129 added it
/// as ESA's backup; since #130 it is asked first, and ESA's TAP server (the only TAP server with the
/// synthetic_photometry_gspc tables) is the backup.
///
/// The mirror holds each release's whole table as Parquet files, one per HEALPix order-5 pixel
/// (pixel = source_id &gt;&gt; 49), rows sorted by source_id, with ESA's column names:
/// <c>{release}/gspc/{pixel/1024:00}/{pixel:00000}.parquet</c>, plus <c>{release}/gspc/manifest.json</c>
/// giving each file's size (release "dr4" or "dr3"). Both were checked value for value against ESA's
/// own bulk files.
///
/// A file of up to <see cref="WholeFileBytes"/> (nearly all of them; most are under 1 MB) is
/// downloaded whole and kept for the session. The larger ones (galactic plane; DR3 up to 76 MB, DR4 36 MB)
/// are read in parts with HTTP range requests: only the footer and the needed columns of the
/// row groups whose source_id range holds a wanted star.
/// </summary>
public static class GspcMirrorService
{
    public const string Root = "https://gaia-mirror.mobs-sync-trigger.workers.dev/";
    /// <summary>The folder of a release's GSPC table: <paramref name="release"/> is "dr4" or "dr3".</summary>
    public static string TableUrl(string release) => $"{Root}{release}/gspc/";
    private static long WholeFileBytes = 8_000_000;   // not const: a test lowers it to read a small file in parts
    // The mirror is asked before ESA, so one that doesn't answer counts as failed after this and ESA is
    // asked instead. Measured through the Worker 2026-12-30: a 10.5 MB file 3.5 s uncached, 0.3 s cached;
    // the largest DR3 file read in parts 3-4 s.
    private static TimeSpan LookupDeadline = TimeSpan.FromSeconds(30);   // not readonly: a test shortens it
    // The manifest (about 0.5 MB, cached by the Worker) took 0.8-1.0 s uncached: a mirror that can't send
    // it in this time is taken as down, so ESA is asked without waiting out LookupDeadline.
    private static TimeSpan ManifestDeadline = TimeSpan.FromSeconds(10);

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"TransitLab/{AppInfo.Version}");
        return h;
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, Dictionary<int, long>> _sizes = [];  // release → (pixel → file bytes), from its manifest
    private static readonly Dictionary<string, byte[]> Files = [];  // file URL → whole file already downloaded
    private static long _filesBytes;
    private const long MaxKeptBytes = 64_000_000;

    /// <summary>The mirror can't be used at all: its file list didn't come. A single file that can't be
    /// read is not this; LookupAsync skips it, or throws that file's own error when no file could be read.</summary>
    public sealed class UnreachableException(string message, Exception? inner) : Exception(message, inner);

    public static string PixelPath(int pixel) => $"{pixel / 1024:00}/{pixel:00000}.parquet";
    public static int PixelOf(long sourceId) => (int)(sourceId >> 49);

    /// <summary>For each wanted source_id that has a row in the release's table ("dr4" or "dr3"), its
    /// magnitude, flux and flux error in the given band (column names as ESA's, e.g. v_jkc_mag, v_jkc_flux, v_jkc_flux_error);
    /// null where the mirror's value is empty. A star with no GSPC row is left out, as in ESA's
    /// answer. A file that can't be read is logged, skipped and counted in FailedFiles, so the other
    /// files' stars still count; throws when the mirror can't be reached or none of the needed files
    /// could be read.</summary>
    public static async Task<(Dictionary<string, (double? Mag, double? Flux, double? FluxErr)> Rows, int FailedFiles)> LookupAsync(
        string release, IEnumerable<string> sourceIds, string magCol, string fluxCol, string fluxErrCol, CancellationToken ct)
    {
        var result = new Dictionary<string, (double?, double?, double?)>();
        var wanted = sourceIds.Select(s => long.TryParse(s, out var l) ? l : -1).Where(l => l >= 0).Distinct()
                              .GroupBy(PixelOf).ToList();
        if (wanted.Count == 0) return (result, 0);
        int failedFiles = 0;

        await Gate.WaitAsync(ct);
        var userCt = ct;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(LookupDeadline);
        ct = deadline.Token;
        try
        {
            Dictionary<int, long> sizes;
            using (var manifestDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                manifestDeadline.CancelAfter(ManifestDeadline);
                try { sizes = await SizesAsync(release, manifestDeadline.Token); }
                catch (OperationCanceledException) when (!userCt.IsCancellationRequested)
                {
                    throw new UnreachableException($"The Gaia mirror didn't send its {release.ToUpperInvariant()} file list within {ManifestDeadline.TotalSeconds:F0} s.", null);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new UnreachableException($"The Gaia mirror's {release.ToUpperInvariant()} file list could not be read: {ex.Message}", ex);
                }
            }
            Exception? failed = null;
            int read = 0;
            var files = wanted.Where(g => sizes.ContainsKey(g.Key)).ToList();   // a pixel without a file has no GSPC star
            for (int f = 0; f < files.Count; f++)
            {
                var group = files[f];
                try { await ReadPixelAsync(release, group.Key, sizes[group.Key], group.OrderBy(x => x).ToArray(), magCol, fluxCol, fluxErrCol, result, ct); read++; }
                catch (OperationCanceledException) when (userCt.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Out of time: the files read so far still count, this one and the rest are lost.
                    failed = new TimeoutException($"The Gaia mirror didn't answer within {LookupDeadline.TotalSeconds:F0} s.");
                    failedFiles += files.Count - f;
                    SessionLogService.Write($"[GaiaComp] Gaia mirror: {failed.Message} {files.Count - f} file(s) not read.");
                    break;
                }
                catch (Exception ex)
                {
                    failed = ex;
                    failedFiles++;
                    SessionLogService.Write($"[GaiaComp] Gaia mirror: {release}/gspc/{PixelPath(group.Key)} could not be read: {ex.Message}");
                }
            }
            if (read == 0 && failed is not null) throw failed;
        }
        finally { Gate.Release(); }
        return (result, failedFiles);
    }

    private static async Task ReadPixelAsync(string release, int pixel, long size, long[] ids, string magCol, string fluxCol, string fluxErrCol,
        Dictionary<string, (double?, double?, double?)> result, CancellationToken ct)
    {
        await using var stream = await OpenAsync(TableUrl(release) + PixelPath(pixel), size, ct);
        await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct);
        var fields = reader.Schema.GetDataFields();
        DataField Field(string name) => fields.FirstOrDefault(f => f.Name == name)
            ?? throw new InvalidDataException($"The mirror's file {release}/gspc/{PixelPath(pixel)} has no column {name}.");
        var sidF = Field("source_id");
        var magF = Field(magCol); var fluxF = Field(fluxCol); var errF = Field(fluxErrCol);

        for (int g = 0; g < reader.RowGroupCount; g++)
        {
            using var rg = reader.OpenRowGroupReader(g);
            var st = rg.GetStatistics(sidF);
            if (st?.MinValue is long lo && st.MaxValue is long hi && !ids.Any(id => id >= lo && id <= hi))
                continue;
            int n = checked((int)rg.RowCount);
            var sid = new long?[n];
            await rg.ReadAsync<long>(sidF, sid.AsMemory(), cancellationToken: ct);
            var rows = new List<(int Row, long Id)>();
            foreach (var id in ids)
            {
                int i = BinarySearch(sid, id);
                if (i >= 0) rows.Add((i, id));
            }
            if (rows.Count == 0) continue;
            var mag = new float?[n]; var flux = new float?[n]; var err = new float?[n];
            await rg.ReadAsync<float>(magF, mag.AsMemory(), cancellationToken: ct);
            await rg.ReadAsync<float>(fluxF, flux.AsMemory(), cancellationToken: ct);
            await rg.ReadAsync<float>(errF, err.AsMemory(), cancellationToken: ct);
            foreach (var (row, id) in rows)
                result[id.ToString()] = (Value(mag[row]), Value(flux[row]), Value(err[row]));
        }
    }

    private static double? Value(float? f) => f is float v && float.IsFinite(v) ? v : null;

    private static int BinarySearch(long?[] sorted, long id)
    {
        int lo = 0, hi = sorted.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            long v = sorted[mid] ?? long.MinValue;
            if (v == id) return mid;
            if (v < id) lo = mid + 1; else hi = mid - 1;
        }
        return -1;
    }

    private static async Task<Dictionary<int, long>> SizesAsync(string release, CancellationToken ct)
    {
        if (_sizes.TryGetValue(release, out var kept)) return kept;
        var json = await Http.GetStringAsync(TableUrl(release) + "manifest.json", ct);
        using var doc = JsonDocument.Parse(json);
        var sizes = new Dictionary<int, long>();
        foreach (var f in doc.RootElement.GetProperty("files").EnumerateObject())
            if (int.TryParse(f.Name, out var pixel)) sizes[pixel] = f.Value.GetProperty("bytes").GetInt64();
        if (sizes.Count == 0) throw new InvalidDataException("The mirror's manifest lists no files.");
        return _sizes[release] = sizes;
    }

    private static async Task<Stream> OpenAsync(string url, long size, CancellationToken ct)
    {
        if (size > WholeFileBytes) return new RangeStream(url, size, ct);
        if (!Files.TryGetValue(url, out var bytes))
        {
            bytes = await Http.GetByteArrayAsync(url, ct);
            if (bytes.Length != size)
                throw new InvalidDataException($"The mirror's file {url[Root.Length..]} is {bytes.Length} bytes, not {size}.");
            if (_filesBytes + bytes.Length > MaxKeptBytes) { Files.Clear(); _filesBytes = 0; }
            Files[url] = bytes; _filesBytes += bytes.Length;
        }
        return new MemoryStream(bytes, writable: false);
    }

    /// <summary>A read-only, seekable view of a remote file that fetches the parts it is asked
    /// for with HTTP range requests, a block of at least 1 MB at a time. <paramref name="lookup"/> is
    /// the lookup's cancellation, also for Parquet.Net's synchronous reads, which pass none.</summary>
    private sealed class RangeStream(string url, long length, CancellationToken lookup) : Stream
    {
        private const int Block = 1 << 20;
        private readonly Dictionary<long, byte[]> _blocks = [];
        private long _pos;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, length); }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            _ => length + offset,
        };

        // Parquet.Net also reads synchronously: this blocks its thread until the part has arrived, so
        // callers run LookupAsync off the UI thread (GaiaCompService does).
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!ct.CanBeCanceled) ct = lookup;
            int done = 0;
            while (done < buffer.Length && _pos < length)
            {
                long start = _pos / Block * Block;
                if (!_blocks.TryGetValue(start, out var block))
                {
                    // One request for every missing block this read needs, so a column chunk of
                    // several MB comes in one range rather than one request per MB.
                    long want = Math.Min(length, _pos + (buffer.Length - done));
                    long end = start;
                    while (end < want && !_blocks.ContainsKey(end)) end += Block;
                    await FetchAsync(start, Math.Min(end, length), ct).ConfigureAwait(false);
                    block = _blocks[start];
                }
                int inBlock = (int)(_pos - start);
                int n = Math.Min(block.Length - inBlock, buffer.Length - done);
                if (n <= 0) break;
                block.AsMemory(inBlock, n).CopyTo(buffer[done..]);
                done += n; _pos += n;
            }
            return done;
        }

        private async Task FetchAsync(long from, long to, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(from, to - 1);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            // A server that ignores Range answers 200 with the whole file: keep all of it.
            long offset = resp.StatusCode == HttpStatusCode.PartialContent ? from : 0;
            if (resp.StatusCode != HttpStatusCode.PartialContent && bytes.Length != length)
                throw new InvalidDataException($"The mirror sent {bytes.Length} bytes for a file of {length}.");
            if (resp.StatusCode != HttpStatusCode.PartialContent) { from = 0; to = length; }
            for (long b = from; b < to; b += Block)
            {
                long s = b - offset;
                int n = (int)Math.Min(Block, length - b);
                if (s < 0 || s + n > bytes.Length)
                    throw new InvalidDataException("The mirror sent less of the file than was asked for.");
                _blocks[b] = bytes.AsSpan((int)s, n).ToArray();
            }
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
