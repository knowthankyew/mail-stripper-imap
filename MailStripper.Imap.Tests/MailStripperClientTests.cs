using System.Net;
using System.Text;
using System.Text.Json;
using MailStripper.Imap.Models;
using MailStripper.Imap.Services;
using MimeKit;
using Xunit;

namespace MailStripper.Imap.Tests;

public class MailStripperClientTests
{
    [Fact]
    public async Task AnalyzeMessageStreamAsync_StreamsRawBytesAndDeserializesReport()
    {
        var expectedResponse = new StripFileResponse(
            Id: "msg-456",
            OneSentenceTitle: "Newsletter digest.",
            ShortSummary: "Summary text.",
            Unsubscribe: new ForensicReportDto(
                Classification: "OneClickPostCandidate",
                Provenance: "TrustedReceivingMx",
                RiskScore: 10,
                SummaryVerdict: "Conforming opt-out.",
                ReconWarning: "Warning text.",
                AuthservIdVerified: true,
                MatchedAuthservId: "mx.local",
                PrimaryTargetHost: "systems-digest.io",
                SterileCurlCommand: "curl ...",
                PoisonSignals: new List<string>(),
                Candidates: new List<ForensicCandidateDto>()
            )
        );

        CapturedHttpRequest? captured = null;
        var fakeHandler = new FakeHttpMessageHandler((req, cap) =>
        {
            captured = cap;
            var json = JsonSerializer.Serialize(expectedResponse);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(fakeHandler);
        var client = new MailStripperClient(httpClient, "http://localhost:5001");

        var rawInputBytes = Encoding.UTF8.GetBytes("From: digest@systems-digest.io\r\nSubject: Test\r\n\r\nBody.");
        using var stream = new MemoryStream(rawInputBytes);
        var result = await client.AnalyzeMessageStreamAsync(stream, "test.eml", expectedAuthservId: "mx.local");

        Assert.NotNull(result);
        Assert.Equal("msg-456", result.Id);
        Assert.Equal("OneClickPostCandidate", result.Unsubscribe?.Classification);
        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("http://localhost:5001/api/strip/file", captured.RequestUri?.ToString());
        Assert.NotNull(captured.ContentType);
        Assert.StartsWith("multipart/form-data", captured.ContentType, StringComparison.OrdinalIgnoreCase);

        // Verify raw request body contains the exact input bytes
        Assert.True(captured.BodyBytes.AsSpan().IndexOf(rawInputBytes) >= 0,
            "Forwarded multipart request body did not contain the exact raw input bytes.");

        // Parse the serialized multipart payload to verify individual fields & headers
        var parsedContentType = ContentType.Parse(captured.ContentType);
        using var bodyStream = new MemoryStream(captured.BodyBytes);
        var multipart = Assert.IsType<Multipart>(MimeEntity.Load(parsedContentType, bodyStream));

        var fileEntity = Assert.Single(multipart, e => e.ContentDisposition?.Parameters["name"] == "file");
        var filePart = Assert.IsType<MessagePart>(fileEntity);
        Assert.Equal("test.eml", filePart.ContentDisposition?.FileName);
        Assert.Equal("message/rfc822", filePart.ContentType.MimeType);
        Assert.NotNull(filePart.Message);
        Assert.Equal("Test", filePart.Message.Subject);

        // Verify the "file" multipart section carries the exact raw input bytes on the wire
        var boundary = parsedContentType.Boundary;
        Assert.False(string.IsNullOrEmpty(boundary));
        var fileHeaderMarker = Encoding.ASCII.GetBytes("message/rfc822");
        var headerPos = captured.BodyBytes.AsSpan().IndexOf(fileHeaderMarker);
        Assert.True(headerPos >= 0);
        var headerEndMarker = Encoding.ASCII.GetBytes("\r\n\r\n");
        var bodyStartRel = captured.BodyBytes.AsSpan(headerPos).IndexOf(headerEndMarker);
        Assert.True(bodyStartRel >= 0);
        var bodyStart = headerPos + bodyStartRel + headerEndMarker.Length;
        var nextBoundaryMarker = Encoding.ASCII.GetBytes($"\r\n--{boundary}");
        var bodyLen = captured.BodyBytes.AsSpan(bodyStart).IndexOf(nextBoundaryMarker);
        Assert.True(bodyLen >= 0);
        Assert.Equal(rawInputBytes, captured.BodyBytes.AsSpan(bodyStart, bodyLen).ToArray());

        var authservEntity = Assert.Single(multipart, e => e.ContentDisposition?.Parameters["name"] == "authservId");
        var authservPart = Assert.IsType<TextPart>(authservEntity);
        Assert.Equal("mx.local", authservPart.Text);
    }

    [Fact]
    public async Task AnalyzeMessageStreamAsync_ThrowsOnNonSuccessStatus()
    {
        var fakeHandler = new FakeHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":\"Invalid MIME message\"}", Encoding.UTF8, "application/json")
            });

        using var httpClient = new HttpClient(fakeHandler);
        var client = new MailStripperClient(httpClient, "http://localhost:5001");

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Invalid raw payload"));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.AnalyzeMessageStreamAsync(stream, "invalid.eml"));
    }

    private sealed record CapturedHttpRequest(
        HttpMethod Method,
        Uri? RequestUri,
        string? ContentType,
        byte[] BodyBytes);

    private class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CapturedHttpRequest, HttpResponseMessage> _responder;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, CapturedHttpRequest, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bodyBytes = request.Content is not null
                ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                : Array.Empty<byte>();
            var captured = new CapturedHttpRequest(
                request.Method,
                request.RequestUri,
                request.Content?.Headers.ContentType?.ToString(),
                bodyBytes);
            return _responder(request, captured);
        }
    }
}
