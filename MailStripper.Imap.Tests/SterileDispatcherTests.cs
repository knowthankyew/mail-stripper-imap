using System.Net;
using System.Text;
using MailStripper.Imap.Models;
using MailStripper.Imap.Services;
using Xunit;

namespace MailStripper.Imap.Tests;

public class SterileDispatcherTests
{
    private static ForensicReportDto CreateValidReport(string targetUri = "https://optout.example.com/one-click") =>
        new(
            Classification: "OneClickPostCandidate",
            Provenance: "TrustedReceivingMx",
            RiskScore: 10,
            SummaryVerdict: "Valid candidate.",
            ReconWarning: "Recon warning.",
            AuthservIdVerified: true,
            MatchedAuthservId: "mx.local",
            PrimaryTargetHost: "optout.example.com",
            SterileCurlCommand: "curl ...",
            PoisonSignals: new List<string>(),
            Candidates: new List<ForensicCandidateDto>
            {
                new("HeaderListUnsubscribe", targetUri, "https", "optout.example.com", true, new List<string>())
            }
        );

    [Fact]
    public async Task DispatchAsync_RefusesNonHttpsSchemeFailClosed()
    {
        var countingHandler = new FakeHttpMessageHandler((_) => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(countingHandler);
        var dispatcher = new SterileUnsubscribeDispatcher(httpClient);
        var report = CreateValidReport();

        var result = await dispatcher.DispatchAsync("http://insecure.example/unsub", report);

        Assert.False(result.Success);
        Assert.Equal(0, result.StatusCode);
        Assert.Contains("https://", result.ErrorMessage);
        Assert.Equal(0, countingHandler.RequestCount);
    }

    [Fact]
    public async Task DispatchAsync_RefusesWhenPoisonSignalsArePresent()
    {
        var countingHandler = new FakeHttpMessageHandler((_) => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(countingHandler);
        var dispatcher = new SterileUnsubscribeDispatcher(httpClient);
        var report = CreateValidReport() with
        {
            PoisonSignals = new List<string> { "Deceptive anchor text detected." }
        };

        var result = await dispatcher.DispatchAsync("https://optout.example.com/trap", report);

        Assert.False(result.Success);
        Assert.Equal(0, result.StatusCode);
        Assert.Contains("poison signals", result.ErrorMessage);
        Assert.Equal(0, countingHandler.RequestCount);
    }

    [Fact]
    public async Task DispatchAsync_RefusesWhenClassifiedAsPoisonOrReconTrap()
    {
        var countingHandler = new FakeHttpMessageHandler((_) => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(countingHandler);
        var dispatcher = new SterileUnsubscribeDispatcher(httpClient);
        var report = CreateValidReport() with
        {
            Classification = "PoisonOrReconTrap"
        };

        var result = await dispatcher.DispatchAsync("https://optout.example.com/trap", report);

        Assert.False(result.Success);
        Assert.Equal(0, result.StatusCode);
        Assert.Contains("PoisonOrReconTrap", result.ErrorMessage);
        Assert.Equal(0, countingHandler.RequestCount);
    }

    [Fact]
    public async Task DispatchAsync_SetsRfc8058BodyAndDiscardsResponse()
    {
        const string secretPayload = "SECRET_TRACKING_PAYLOAD_12345";
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var trackingContent = new TrackingHttpContent(secretPayload);

        var fakeHandler = new FakeHttpMessageHandler((req) =>
        {
            capturedRequest = req;
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = trackingContent
            };
        });

        using var httpClient = new HttpClient(fakeHandler);
        var dispatcher = new SterileUnsubscribeDispatcher(httpClient);
        var report = CreateValidReport();

        var result = await dispatcher.DispatchAsync("https://optout.systems-digest.io/one-click", report);

        Assert.True(result.Success);
        Assert.Equal(200, result.StatusCode);
        Assert.Null(result.ErrorMessage);
        Assert.DoesNotContain(secretPayload, result.ErrorMessage ?? string.Empty);
        Assert.NotNull(capturedRequest);
        Assert.Equal(HttpMethod.Post, capturedRequest.Method);
        Assert.Equal("https://optout.systems-digest.io/one-click", capturedRequest.RequestUri?.ToString());
        Assert.Equal("List-Unsubscribe=One-Click", capturedBody);
        Assert.False(trackingContent.ContentReadAttempted, "Dispatcher must not read or buffer remote response content.");
        Assert.True(trackingContent.Disposed, "Dispatcher must dispose the remote response content.");
    }

    private sealed class TrackingHttpContent : HttpContent
    {
        private readonly byte[] _payload;

        public TrackingHttpContent(string payload)
        {
            _payload = Encoding.UTF8.GetBytes(payload);
        }

        public bool ContentReadAttempted { get; private set; }
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            ContentReadAttempted = true;
            return stream.WriteAsync(_payload, 0, _payload.Length);
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            ContentReadAttempted = true;
            return Task.FromResult<Stream>(new MemoryStream(_payload, writable: false));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _payload.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposed = true;
            }
            base.Dispose(disposing);
        }
    }

    private class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int RequestCount { get; private set; }

        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(_responder(request));
        }
    }
}
