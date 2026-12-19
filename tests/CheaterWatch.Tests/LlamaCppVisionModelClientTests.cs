using System.Net;
using System.Text;
using System.Text.Json;
using CheaterWatch.Core.Models;
using CheaterWatch.Infrastructure.Media;
using StbImageNext;
using StbImageNext.Encoders;

namespace CheaterWatch.Tests;

public sealed class LlamaCppVisionModelClientTests
{
    private static readonly byte[] PngBytes = PngEncoder.EncodeToByteArray(
        [32, 64, 128, byte.MaxValue],
        1,
        1,
        ColorComponents.RedGreenBlueAlpha);
    private static readonly Guid EvidenceId = Guid.Parse("df88c58b-889e-4262-8a8b-5db44e92ff2e");
    private static readonly Guid SessionId = Guid.Parse("68df9ab7-fcc4-45ed-8a4c-a9caf599f6e1");
    private static readonly DateTimeOffset CapturedAtUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    [Fact]
    public async Task SendsActualImagesAndTimestampedContextToLocalVisionModel()
    {
        JsonDocument? sentRequest = null;
        Uri? chatEndpoint = null;
        Uri? modelsEndpoint = null;
        using var httpClient = CreateHttpClient(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                modelsEndpoint = request.RequestUri;
                return CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}""");
            }

            chatEndpoint = request.RequestUri;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            sentRequest = JsonDocument.Parse(body);
            return CreateChatResponse(
                """
                {"events":[{"description":"A player avatar is visible","category":"Other","start_frame_index":0,"end_frame_index":1,"visible_evidence":"The avatar is near the center","confidence":0.8,"uncertainty_notes":"Player identity is unclear"}]}
                """);
        });
        var client = CreateClient(httpClient);
        await client.RefreshAvailabilityAsync();

        var response = await client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1), CreateFrame(2)));

        using (sentRequest)
        {
            Assert.NotNull(sentRequest);
            var root = sentRequest!.RootElement;
            Assert.Equal("local-vision-model", root.GetProperty("model").GetString());
            Assert.False(root.GetProperty("stream").GetBoolean());
            Assert.Equal(0, root.GetProperty("temperature").GetDouble());
            Assert.Contains("start_frame_index", root.GetProperty("response_format")
                .GetProperty("json_schema").GetProperty("schema").GetRawText());
            var message = root.GetProperty("messages")[0];
            Assert.Contains("00:00:01", message.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal("image_url", message.GetProperty("content")[1].GetProperty("type").GetString());
            Assert.Equal(
                $"data:image/png;base64,{Convert.ToBase64String(PngBytes)}",
                message.GetProperty("content")[1].GetProperty("image_url").GetProperty("url").GetString());
            Assert.Equal(
                $"data:image/png;base64,{Convert.ToBase64String(PngBytes)}",
                message.GetProperty("content")[2].GetProperty("image_url").GetProperty("url").GetString());
        }

        Assert.EndsWith("/v1/models", modelsEndpoint?.AbsolutePath);
        Assert.EndsWith("/v1/chat/completions", chatEndpoint?.AbsolutePath);
        Assert.Equal("local-vision-model", client.LoadedModelId);
        var item = Assert.Single(response.Events!);
        Assert.Equal(0, item.StartFrameIndex);
        Assert.Equal(1, item.EndFrameIndex);
        Assert.Equal(0.8, item.Confidence);
        Assert.NotNull(response.Metrics);
        Assert.Equal(1, response.Metrics!.Images[0].Width);
        Assert.Equal(1, response.Metrics.Images[0].Height);
        Assert.Equal(PngBytes.Length, response.Metrics.Images[0].EncodedBytes);
        Assert.True(response.Metrics.RequestPayloadBytes > PngBytes.Length);
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("""{"events":[{}]}""")]
    [InlineData("""{"not_events":[]}""")]
    public async Task RejectsMalformedOrIncompleteStructuredModelResponses(string content)
    {
        using var httpClient = CreateHttpClient((request, _) => Task.FromResult(
            request.Method == HttpMethod.Get
                ? CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}""")
                : CreateChatResponse(content)));
        var client = CreateClient(httpClient);
        await client.RefreshAvailabilityAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1))));
    }

    [Fact]
    public async Task ReportsUnavailableWhenTheModelIsNotInstalled()
    {
        using var httpClient = CreateHttpClient((_, _) =>
            Task.FromResult(CreateModelsResponse("""{"data":[{"id":"other-model"}]}""")));
        var client = CreateClient(httpClient, new LlamaCppVisionModelOptions { ModelName = "expected-model" });

        await client.RefreshAvailabilityAsync();

        Assert.False(client.IsAvailable);
        Assert.Contains("does not expose model 'expected-model'", client.UnavailableReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1))));
    }

    [Fact]
    public async Task AcceptsTheExpectedModelWhenLlamaCppReportsItsAbsolutePath()
    {
        const string modelPath = @"C:\models\SmolVLM2-2.2B-Instruct-Q4_K_M.gguf";
        JsonDocument? sentRequest = null;
        using var httpClient = CreateHttpClient(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return CreateModelsResponse(JsonSerializer.Serialize(
                    new { data = new[] { new { id = modelPath } } }));
            }

            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            sentRequest = JsonDocument.Parse(body);
            return CreateChatResponse("""{"events":[]}""");
        });
        var client = CreateClient(
            httpClient,
            new LlamaCppVisionModelOptions { ModelName = "SmolVLM2-2.2B-Instruct-Q4_K_M.gguf" });

        await client.RefreshAvailabilityAsync();
        var response = await client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1)));

        Assert.True(client.IsAvailable);
        Assert.Equal(modelPath, client.LoadedModelId);
        Assert.Empty(response.Events!);
        using (sentRequest)
        {
            Assert.NotNull(sentRequest);
            Assert.Equal(modelPath, sentRequest!.RootElement.GetProperty("model").GetString());
        }
    }

    [Fact]
    public async Task MarksTheVisionProviderUnavailableWhenTheServerRejectsImageInference()
    {
        using var httpClient = CreateHttpClient((request, _) => Task.FromResult(
            request.Method == HttpMethod.Get
                ? CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}""")
                : new HttpResponseMessage(HttpStatusCode.BadRequest)));
        var client = CreateClient(httpClient);
        await client.RefreshAvailabilityAsync();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1))));

        Assert.Contains("HTTP 400", exception.Message);
        Assert.False(client.IsAvailable);
        Assert.Contains("rejected the request", client.UnavailableReason);
    }

    [Fact]
    public async Task CancellationStopsTheLocalModelRequest()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpClient = CreateHttpClient(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}""");
            }

            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return CreateResponse("{}");
        });
        var client = CreateClient(httpClient);
        await client.RefreshAvailabilityAsync();
        using var cancellation = new CancellationTokenSource();

        var analysis = client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1)), cancellation.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => analysis);
    }

    [Fact]
    public async Task RetriesOnlyTheFailedRequestAndReportsAttemptCount()
    {
        var postCount = 0;
        using var httpClient = CreateHttpClient((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return Task.FromResult(CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}"""));
            }

            return Task.FromResult(Interlocked.Increment(ref postCount) == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : CreateChatResponse("""{"events":[]}"""));
        });
        var client = CreateClient(httpClient, new LlamaCppVisionModelOptions
        {
            MaximumRequestRetries = 1
        });
        await client.RefreshAvailabilityAsync();

        var response = await client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1)));

        Assert.Equal(2, postCount);
        Assert.Equal(2, response.Metrics!.Attempts);
        Assert.True(client.IsAvailable);
    }

    [Fact]
    public async Task DistinguishesRequestTimeoutAndReportsBoundedAttempts()
    {
        var postCount = 0;
        using var httpClient = CreateHttpClient(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}""");
            }

            Interlocked.Increment(ref postCount);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return CreateResponse("{}");
        });
        var client = CreateClient(httpClient, new LlamaCppVisionModelOptions
        {
            MaximumRequestRetries = 0,
            RequestTimeout = TimeSpan.FromMilliseconds(50)
        });
        await client.RefreshAvailabilityAsync();

        var exception = await Assert.ThrowsAsync<VisionModelRequestTimeoutException>(() =>
            client.AnalyzeFramesAsync(CreateRequest(CreateFrame(1))));

        Assert.Equal(1, postCount);
        Assert.Equal(1, exception.Metrics.Attempts);
        Assert.True(exception.Metrics.RequestDuration >= TimeSpan.FromMilliseconds(50));
        Assert.Single(exception.Metrics.Images);
    }

    [Fact]
    public async Task RejectsImagesOutsideTheConfiguredBounds()
    {
        using var httpClient = CreateHttpClient((_, _) =>
            Task.FromResult(CreateModelsResponse("""{"data":[{"id":"local-vision-model"}]}""")));
        var options = new LlamaCppVisionModelOptions { MaximumImageBytes = 10 };
        var client = CreateClient(httpClient, options);
        await client.RefreshAvailabilityAsync();
        var oversizedFrame = CreateFrame(1) with
        {
            EncodedImage = new byte[11]
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.AnalyzeFramesAsync(CreateRequest(oversizedFrame)));
    }

    [Fact]
    public void RejectsNonLocalModelEndpoints()
    {
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(CreateResponse("{}"))));

        Assert.Throws<ArgumentException>(() => new LlamaCppVisionModelClient(
            httpClient,
            new LlamaCppVisionModelOptions { Endpoint = new Uri("https://example.com") }));
    }

    [Fact]
    public void RejectsImageLimitsThatWouldMakeRequestMemoryUnbounded()
    {
        using var httpClient = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(CreateResponse("{}"))));

        Assert.Throws<ArgumentException>(() => new LlamaCppVisionModelClient(
            httpClient,
            new LlamaCppVisionModelOptions { MaximumImageBytes = 17 * 1024 * 1024 }));
    }

    private static HttpClient CreateHttpClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHandler(send))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

    private static LlamaCppVisionModelClient CreateClient(
        HttpClient httpClient,
        LlamaCppVisionModelOptions? options = null) =>
        new(httpClient, options ?? new LlamaCppVisionModelOptions());

    private static HttpResponseMessage CreateModelsResponse(string content) => CreateResponse(content);

    private static HttpResponseMessage CreateChatResponse(string content) =>
        CreateResponse(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }));

    private static HttpResponseMessage CreateResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static VisionModelRequest CreateRequest(params VisionModelFrame[] frames) =>
        new(EvidenceId, SessionId, "Roblox", frames);

    private static VisionModelFrame CreateFrame(int second)
    {
        var offset = TimeSpan.FromSeconds(second);
        return new VisionModelFrame(
            EvidenceId,
            SessionId,
            offset,
            CapturedAtUtc.Add(offset),
            "image/png",
            PngBytes);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
