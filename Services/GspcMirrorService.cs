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
/// Issue #129: Gaia DR3 GSPC synthetic photometry from the ArtTrail Gaia mirror, used only when
/// ESA's TAP server (the only TAP server with gaiadr3.synthetic_photometry_gspc) fails.
///
/// The mirror holds the whole table as Parquet files, one per HEALPix order-5 pixel
/// (pixel = source_id &gt;&gt; 49), rows sorted by source_id, with ESA's column names:
/// <c>dr3/gspc/{pixel/1024:00}/{pixel:00000}.parquet</c>, plus <c>dr3/gspc/manifest.json</c>
/// giving each file's size. It was checked value for value against ESA's own bulk files.
///
/// A file of up to <see cref="WholeFileBytes"/> (nearly all of them; most are under 1 MB) is
/// downloaded whole and kept for the session. The few larger ones (galactic plane, up to 76 MB)
/// are read in parts with HTTP range requests: only the footer and the needed columns of the
/// row groups whose source_id range holds a wanted star.
/// </summary>
public static class GspcMirrorService
{
    public const string BaseUrl = "https://gaia-mirror.mobs-sync-trigger.workers.dev/dr3/gspc/";
    private static long WholeFileBytes = 8_000_000;   // not const: a test lowers it to read a small file in parts
    // A mirror that doesn't answer counts as failed after this, so Fetch Comps goes on without it. The
    // largest file read in parts took 3-4 s; a whole file (8 MB at most) about 3 s at 25 Mbit/s.
    private static TimeSpan LookupDeadline = TimeSpan.FromSeconds(60);   // not readonly: a test shortens it

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"TransitLab/{AppInfo.Version}");
        return h;
    }

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Dictionary<int, long>? _sizes;              // pixel → file bytes, from the manifest
    private static readonly Dictionary<int, byte[]> Files = []; // whole files already downloaded
    private static long _filesBytes;
    private const long MaxKeptBytes = 64_000_000;

    public static string PixelPath(int pixel) => $"{pixel / 1024:00}/{pixel:00000}.parquet";
    public static int PixelOf(long sourceId) => (int)(sourceId >> 49);

    /// <summary>For each wanted source_id that has a row, its magnitude, flux and flux error in
    /// the given band (column names as ESA's, e.g. v_jkc_mag, v_jkc_flux, v_jkc_flux_error);
    /// null where the mirror's value is empty. A star with no GSPC row is left out, as in ESA's
    /// answer. A file that can't be read is logged, skipped and counted in FailedFiles, so the other
    /// files' stars still count; throws when the mirror can't be reached or none of the needed files
    /// could be read.</summary>
    public static async Task<(Dictionary<string, (double? Mag, double? Flux, double? FluxErr)> Rows, int FailedFiles)> LookupAsync(
        IEnumerable<string> sourceIds, string magCol, string fluxCol, string fluxErrCol, CancellationToken ct)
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
            try { sizes = await SizesAsync(ct); }
            catch (OperationCanceledException) when (!userCt.IsCancellationRequested && ct.IsCancellationRequested)
            {
                throw new TimeoutException($"The Gaia mirror didn't answer within {LookupDeadline.TotalSeconds:F0} s.");
            }
            Exception? failed = null;
            int read = 0;
            var files = wanted.Where(g => sizes.ContainsKey(g.Key)).ToList();   // a pixel without a file has no GSPC star
            for (int f = 0; f < files.Count; f++)
            {
                var group = files[f];
                try { await ReadPixelAsync(group.Key, sizes[group.Key], group.OrderBy(x => x).ToArray(), magCol, fluxCol, fluxErrCol, result, ct); read++; }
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
                    SessionLogService.Write($"[GaiaComp] Gaia mirror: {PixelPath(group.Key)} could not be read: {ex.Message}");
                }
            }
            if (read == 0 && failed is not null) throw failed;
        }
        finally { Gate.Release(); }
        return (result, failedFiles);
    }

    private static async Task ReadPixelAsync(int pixel, long size, long[] ids, string magCol, string fluxCol, string fluxErrCol,
        Dictionary<string, (double?, double?, double?)> result, CancellationToken ct)
    {
        await using var stream = await OpenAsync(pixel, size, ct);
        await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct);
        var fields = reader.Schema.GetDataFields();
        DataField Field(string name) => fields.FirstOrDefault(f => f.Name == name)
            ?? throw new InvalidDataException($"The mirror's file {PixelPath(pixel)} has no column {name}.");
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

    private static async Task<Dictionary<int, long>> SizesAsync(CancellationToken ct)
    {
        if (_sizes is not null) return _sizes;
        var json = await Http.GetStringAsync(BaseUrl + "manifest.json", ct);
        using var doc = JsonDocument.Parse(json);
        var sizes = new Dictionary<int, long>();
        foreach (var f in doc.RootElement.GetProperty("files").EnumerateObject())
            if (int.TryParse(f.Name, out var pixel)) sizes[pixel] = f.Value.GetProperty("bytes").GetInt64();
        if (sizes.Count == 0) throw new InvalidDataException("The mirror's manifest lists no files.");
        return _sizes = sizes;
    }

    private static async Task<Stream> OpenAsync(int pixel, long size, CancellationToken ct)
    {
        if (size > WholeFileBytes) return new RangeStream(BaseUrl + PixelPath(pixel), size, ct);
        if (!Files.TryGetValue(pixel, out var bytes))
        {
            bytes = await Http.GetByteArrayAsync(BaseUrl + PixelPath(pixel), ct);
            if (bytes.Length != size)
                throw new InvalidDataException($"The mirror's file {PixelPath(pixel)} is {bytes.Length} bytes, not {size}.");
            if (_filesBytes + bytes.Length > MaxKeptBytes) { Files.Clear(); _filesBytes = 0; }
            Files[pixel] = bytes; _filesBytes += bytes.Length;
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
