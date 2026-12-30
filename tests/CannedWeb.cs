using System.Net;
using System.Reflection;

// Answers a service's web requests from memory: a test needs no network, and knows the reply. No reply is no network.
sealed class CannedWeb(Func<string, string?> reply) : HttpMessageHandler
{
    public int Requests;
    public Action? Halfway;   // called when half of a reply has arrived
    public bool Late;         // the reply comes from another thread, and not at once
    public Func<string, byte[]?>? Binary;   // a reply that isn't text (a signature); asked before reply
    public Func<string, string, string?>? Posted;   // a reply chosen by the request's body too (url, body); asked first
    public long BytesSent;                  // the bytes of all replies so far
    public Func<string, string, bool>? Busy;   // (url, body): answered 503 Service Unavailable, as a busy server does
    public Func<HttpRequestMessage, bool>? Hang;   // a request whose reply never comes: only cancelling it ends it

    /// <summary>From here on no service of the app reaches the network, whatever a test makes it ask for.</summary>
    public static void NoNetwork() => new CannedWeb(_ => null).InPlaceOf(
        [.. typeof(TransitLab.App).Assembly.GetTypes().Where(t => t.GetField("Http", BindingFlags.NonPublic | BindingFlags.Static)?.FieldType == typeof(HttpClient))]);

    public CannedWeb InPlaceOf(params Type[] services)
    {
        foreach (var service in services)
        {
            var client = service.GetField("Http", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
            typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(client, this);
        }
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests++;
        if (Hang?.Invoke(request) == true) return Task.Delay(Timeout.Infinite, ct).ContinueWith<HttpResponseMessage>(_ => throw new OperationCanceledException(ct));
        return Late ? Task.Run(() => Answer(request)) : Answer(request);
    }

    private Task<HttpResponseMessage> Answer(HttpRequestMessage request)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        var sent = request.Content is null ? "" : Uri.UnescapeDataString(request.Content.ReadAsStringAsync().GetAwaiter().GetResult().Replace('+', ' '));
        if (Busy?.Invoke(url, sent) == true)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") });
        var posted = Posted is null || request.Content is null ? null : Posted(url, sent);
        var bytes = (posted is not null ? System.Text.Encoding.UTF8.GetBytes(posted) : null)
            ?? Binary?.Invoke(url) ?? (reply(url) is { } body ? System.Text.Encoding.UTF8.GetBytes(body) : null);
        if (bytes is null) throw new HttpRequestException("No network in this test.");
        // A range request is answered with that part, as a server that supports ranges does.
        if (request.Headers.Range?.Ranges.SingleOrDefault() is { From: long from, To: long to } && from < bytes.Length)
        {
            var part = bytes[(int)from..(int)Math.Min(to + 1, bytes.Length)];
            BytesSent += part.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new TwoHalves(part, this)) });
        }
        BytesSent += bytes.Length;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TwoHalves(bytes, this)) });
    }

    sealed class TwoHalves(byte[] bytes, CannedWeb web) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position > 0 && Position < Length) web.Halfway?.Invoke();
            ct.ThrowIfCancellationRequested();
            return base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, (Length + 1) / 2)], ct);
        }
    }
}
