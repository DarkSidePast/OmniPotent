using System.Net;
using System.Text;
using System.Text.Json;
using CheaterWatch.App.Services;
using CheaterWatch.App.ViewModels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CheaterWatch.Tests;

public sealed class LocalChatViewModelTests
{
    [Fact]
    public async Task SendsEarlierTurnsAsConversationHistory()
    {
        var requests = new List<string>();
        using var httpClient = CreateHttpClient(async (request, cancellationToken) =>
        {
            requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return CreateStreamingResponse();
        });
        var viewModel = CreateViewModel(httpClient);

        await SendAndWaitForReplyAsync(viewModel, "First question");
        await SendAndWaitForReplyAsync(viewModel, "Second question");

        Assert.Equal(2, requests.Count);
        using var request = JsonDocument.Parse(requests[1]);
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal("First question", messages[0].GetProperty("content").GetString());
        Assert.Equal("reply", messages[1].GetProperty("content").GetString());
        Assert.Equal("Second question", messages[2].GetProperty("content").GetString());
    }

    [Fact]
    public async Task StopCommandCancelsTheActiveGeneration()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpClient = CreateHttpClient(async (_, cancellationToken) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var viewModel = CreateViewModel(httpClient);
        viewModel.InputText = "Cancel this";

        viewModel.SendCommand.Execute(null);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(viewModel.IsGenerating);

        viewModel.StopCommand.Execute(null);
        await WaitUntilAsync(() => !viewModel.IsGenerating);

        Assert.Single(viewModel.Messages);
        Assert.Equal("Cancel this", viewModel.Messages[0].Content);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public void ClearCommandClearsConversationAndDraft()
    {
        using var httpClient = CreateHttpClient((_, _) =>
            throw new InvalidOperationException("Clear must not send a request."));
        var viewModel = CreateViewModel(httpClient);
        viewModel.Messages.Add(new LocalChatMessageViewModel("user", true, "Old message"));
        viewModel.InputText = "Draft message";

        viewModel.ClearCommand.Execute(null);

        Assert.Empty(viewModel.Messages);
        Assert.False(viewModel.HasMessages);
        Assert.Equal(string.Empty, viewModel.InputText);
        Assert.False(viewModel.HasError);
    }

    private static LocalChatViewModel CreateViewModel(HttpClient httpClient) =>
        new(
            new LocalChatClient(httpClient),
            new TestApplicationLifetime(),
            NullLogger<LocalChatViewModel>.Instance);

    private static HttpClient CreateHttpClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHttpMessageHandler(send));

    private static HttpResponseMessage CreateStreamingResponse() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                data: {"choices":[{"delta":{"content":"reply"}}]}

                data: [DONE]

                """,
                Encoding.UTF8,
                "text/event-stream")
        };

    private static async Task SendAndWaitForReplyAsync(LocalChatViewModel viewModel, string prompt)
    {
        viewModel.InputText = prompt;
        viewModel.SendCommand.Execute(null);
        await WaitUntilAsync(() =>
            !viewModel.IsGenerating &&
            viewModel.Messages.LastOrDefault()?.Content == "reply");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class TestApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
