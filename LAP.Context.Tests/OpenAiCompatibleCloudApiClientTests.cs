using System.Net;
using System.Text;
using LAP.Core.Chat;
using LAP.Models.Engines.Api;

namespace LAP.Context.Tests;

[TestClass]
public class OpenAiCompatibleCloudApiClientTests
{
    [DataTestMethod]
    [DataRow("https://host.com", "https://host.com/v1/")]
    [DataRow("https://host.com/", "https://host.com/v1/")]
    [DataRow("https://host.com/v1", "https://host.com/v1/")]
    [DataRow("https://host.com/v1/", "https://host.com/v1/")]
    [DataRow("https://host.com/proxy/path", "https://host.com/proxy/path/v1/")]
    [DataRow("https://host.com/proxy/path/v1", "https://host.com/proxy/path/v1/")]
    public void NormalizeApiRoot_AddsVersionWithoutDroppingPrefix(string input, string expected)
    {
        Assert.AreEqual(expected, OpenAiCompatibleCloudApiClient.NormalizeApiRoot(input).AbsoluteUri);
    }

    [TestMethod]
    public async Task GetModelsAsync_ReturnsConfiguredModelWithoutNetworkRequest()
    {
        var handler = new RecordingHandler(_ => throw new AssertFailedException("Unexpected HTTP request."));
        using var client = new HttpClient(handler);
        var api = new OpenAiCompatibleCloudApiClient(client, "https://example.test/proxy", "model-x", "secret");

        IReadOnlyList<string> models = await api.GetModelsAsync(new Uri("https://ignored.test"));

        CollectionAssert.AreEqual(new[] { "model-x" }, models.ToArray());
        Assert.AreEqual(0, handler.RequestCount);
    }

    [TestMethod]
    public async Task CompleteAsync_SendsBearerToPathPrefixedEndpoint()
    {
        var handler = new RecordingHandler(request =>
        {
            Assert.AreEqual("https://example.test/proxy/path/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("test-secret", request.Headers.Authorization?.Parameter);
            return JsonResponse("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        });
        using var client = new HttpClient(handler);
        var api = new OpenAiCompatibleCloudApiClient(client, "https://example.test/proxy/path/v1/", "model-x", "test-secret");

        string result = await api.CompleteAsync(
            new Uri("https://ignored.test"), "model-x",
            [new ChatMessage(ChatRole.User, "hello")], 100);

        Assert.AreEqual("ok", result);
    }

    [TestMethod]
    public async Task CompleteAsync_HttpErrorDoesNotExposeResponseBody()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("reflected-secret test-secret")
        });
        using var client = new HttpClient(handler);
        var api = new OpenAiCompatibleCloudApiClient(client, "https://example.test", "model-x", "test-secret");

        HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            api.CompleteAsync(new Uri("https://ignored.test"), "model-x",
                [new ChatMessage(ChatRole.User, "hello")], 10));

        StringAssert.Contains(error.Message, "401");
        Assert.IsFalse(error.Message.Contains("test-secret", StringComparison.Ordinal));
        Assert.IsFalse(error.Message.Contains("reflected-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task CompleteStreamingAsync_ParsesStandardSseAndHonorsCancellation()
    {
        const string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hi\"},\"finish_reason\":null}]}\n\n" +
                           "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                           "data: [DONE]\n\n";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        });
        using var client = new HttpClient(handler);
        var api = new OpenAiCompatibleCloudApiClient(client, "https://example.test", "model-x", "key");

        var fragments = new List<string>();
        await foreach (string fragment in api.CompleteStreamingAsync(
                           new Uri("https://ignored.test"), "model-x",
                           [new ChatMessage(ChatRole.User, "hello")], 10))
            fragments.Add(fragment);

        CollectionAssert.AreEqual(new[] { "Hi" }, fragments);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (string _ in api.CompleteStreamingAsync(
                               new Uri("https://ignored.test"), "model-x",
                               [new ChatMessage(ChatRole.User, "hello")], 10,
                               cancellation.Token)) { }
        });
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
