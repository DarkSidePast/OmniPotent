using System.Net;
using System.Text;
using System.Text.Json;
using CheaterWatch.App.Services;

namespace CheaterWatch.Tests;

public sealed class LocalChatClientTests
{
    [Fact]
    public async Task SendsConversationAndStreamsAssistantText()
    {
        JsonDocument? sentRequest = null;
        Uri? requestUri = null;
        using var httpClient = CreateHttpClient(async (request, cancellationToken) =>
        {
            requestUri = request.RequestUri;
            sentRequest = JsonDocument.Parse(
                await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    data: {"choices":[{"delta":{"role":"assistant"}}]}

                    data: {"choices":[{"delta":{"content":"Hello "}}]}

                    data: {"choices":[{"delta":{"content":"there."}}]}

                    data: [DONE]

                    """,
                    Encoding.UTF8,
                    "text/event-stream")
            };
        });
        var client = new LocalChatClient(httpClient);
        var output = new StringBuilder();

        await client.SendAsync(
            [new LocalChatRequestMessage("user", "Hi"), new LocalChatRequestMessage("assistant", "Hello")],
            new InlineProgress<string>(text => output.Append(text)));

        Assert.Equal("http://127.0.0.1:8080/v1/chat/completions", requestUri?.AbsoluteUri);
        Assert.Equal("Hello there.", output.ToString());
        using (sentRequest)
        {
            Assert.NotNull(sentRequest);
            var root = sentRequest!.RootElement;
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.Equal(2, root.GetProperty("messages").GetArrayLength());
            Assert.Equal("user", root.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("Hi", root.GetProperty("messages")[0].GetProperty("content").GetString());
            Assert.Equal("assistant", root.GetProperty("messages")[1].GetProperty("role").GetString());
        }
    }

    [Fact]
    public async Task IncludesServerErrorDetailsForUnavailableRequests()
    {
        using var httpClient = CreateHttpClient((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("model is loading")
            }));
        var client = new LocalChatClient(httpClient);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SendAsync([new LocalChatRequestMessage("user", "Hi")], null));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        Assert.Contains("model is loading", exception.Message);
    }

    [Fact]
    public async Task CancelsAnInFlightGeneration()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpClient = CreateHttpClient(async (_, cancellationToken) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var client = new LocalChatClient(httpClient);
        using var cancellation = new CancellationTokenSource();

        var generation = client.SendAsync(
            [new LocalChatRequestMessage("user", "Hi")],
            null,
            cancellation.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => generation);
    }

    private static HttpClient CreateHttpClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHttpMessageHandler(send));

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
