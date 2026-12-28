using System.Net;
using System.Reflection;

// Answers a service's web requests from memory: a test needs no network, and knows the reply. No reply is no network.
sealed class CannedWeb(Func<string, string?> reply) : HttpMessageHandler
{
    public int Requests;
    public Action? Halfway;   // called when half of a reply has arrived
    public bool Late;         // the reply comes from another thread, and not at once
    public Func<string, byte[]?>? Binary;   // a reply that isn't text (a signature); asked before reply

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
        return Late ? Task.Run(() => Answer(request)) : Answer(request);
    }

    private Task<HttpResponseMessage> Answer(HttpRequestMessage request)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        var bytes = Binary?.Invoke(url) ?? (reply(url) is { } body ? System.Text.Encoding.UTF8.GetBytes(body) : null);
        return bytes is not null
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TwoHalves(bytes, this)) })
            : throw new HttpRequestException("No network in this test.");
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
