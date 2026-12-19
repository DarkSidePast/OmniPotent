using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CheaterWatch.Core.Abstractions;
using CheaterWatch.Core.Models;

namespace CheaterWatch.Infrastructure.Media;

public sealed class LlamaCppVisionModelClient : IVisionModelClient
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private const long MaximumPixelCount = 33_177_600;
    private const int MaximumAllowedImageBytes = 16 * 1024 * 1024;
    private const int MaximumAllowedTotalImageBytes = 32 * 1024 * 1024;
    private const int MaximumAllowedResponseBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonElement ResponseSchema = CreateResponseSchema();
    private readonly HttpClient _httpClient;
    private readonly LlamaCppVisionModelOptions _options;
    private string? _loadedModelId;
    private bool _isAvailable;
    private string? _unavailableReason = "The local llama.cpp model has not been checked.";

    public LlamaCppVisionModelClient(HttpClient httpClient, LlamaCppVisionModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        _httpClient = httpClient;
        _options = options;
    }

    public bool IsAvailable => _isAvailable;
    public string? UnavailableReason => _unavailableReason;
    public string? LoadedModelId => _loadedModelId;
    public event EventHandler? AvailabilityChanged;

    public async Task RefreshAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeout.Token);

        try
        {
            using var response = await _httpClient.GetAsync(
                    new Uri(_options.Endpoint, "v1/models"),
                    HttpCompletionOption.ResponseHeadersRead,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                SetUnavailable($"The local llama.cpp server returned HTTP {(int)response.StatusCode}.");
                return;
            }

            var body = await ReadLimitedContentAsync(
                    response.Content,
                    _options.MaximumResponseBytes,
                    linkedCancellation.Token)
                .ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (!TryFindModel(document.RootElement, _options.ModelName, out var modelId))
            {
                SetUnavailable(_options.ModelName is null
                    ? "The local llama.cpp server did not report a loaded model."
                    : $"The local llama.cpp server does not expose model '{_options.ModelName}'.");
                return;
            }

            SetAvailable(modelId);
        }
        catch (HttpRequestException exception)
        {
            SetUnavailable($"The local llama.cpp server is unavailable: {exception.Message}");
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested &&
            timeout.IsCancellationRequested)
        {
            SetUnavailable("The local llama.cpp server did not respond within 2 seconds.");
        }
        catch (JsonException exception)
        {
            SetUnavailable($"The local llama.cpp server returned invalid model metadata: {exception.Message}");
        }
        catch (InvalidDataException exception)
        {
            SetUnavailable(exception.Message);
        }
    }

    public async Task<VisionModelResponse> AnalyzeFramesAsync(
        VisionModelRequest request,
        CancellationToken cancellationToken = default) =>
        await AnalyzeFramesAsync(request, progress: null, cancellationToken).ConfigureAwait(false);

    public async Task<VisionModelResponse> AnalyzeFramesAsync(
        VisionModelRequest request,
        IProgress<VisionModelRequestProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_isAvailable)
        {
            throw new InvalidOperationException(_unavailableReason);
        }

        ValidateRequest(request);
        var prompt = CreatePrompt(request);
        var payload = new
        {
            model = _loadedModelId,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt }
                    }.Concat(request.Frames.Select(frame => (object)new
                    {
                        type = "image_url",
                        image_url = new
                        {
                            url = $"data:{frame.MediaType};base64,{Convert.ToBase64String(frame.EncodedImage.Span)}"
                        }
                    }))
                        .ToArray()
                }
            },
            stream = false,
            temperature = 0,
            max_tokens = _options.MaximumOutputTokens,
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "gameplay_events",
                    strict = true,
                    schema = ResponseSchema
                }
            }
        };
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var imageMetrics = CreateImageMetrics(request.Frames);
        var maximumAttempts = _options.MaximumRequestRetries + 1;
        var timer = Stopwatch.StartNew();

        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            using var timeout = new CancellationTokenSource(_options.RequestTimeout);
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeout.Token);
            using var message = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(_options.Endpoint, "v1/chat/completions"))
            {
                Content = new ByteArrayContent(requestBytes)
            };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            progress?.Report(new VisionModelRequestProgress(
                attempt,
                maximumAttempts,
                requestBytes.LongLength,
                imageMetrics,
                timer.Elapsed));
            try
            {
                using var response = await _httpClient.SendAsync(
                        message,
                        HttpCompletionOption.ResponseHeadersRead,
                        linkedCancellation.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new HttpRequestException(
                        $"The local llama.cpp server returned HTTP {(int)response.StatusCode}.",
                        inner: null,
                        response.StatusCode);
                }

                var body = await ReadLimitedContentAsync(
                        response.Content,
                        _options.MaximumResponseBytes,
                        linkedCancellation.Token)
                    .ConfigureAwait(false);
                using var envelope = JsonDocument.Parse(body);
                if (!envelope.RootElement.TryGetProperty("choices", out var choicesElement) ||
                    choicesElement.ValueKind != JsonValueKind.Array ||
                    choicesElement.GetArrayLength() == 0 ||
                    !choicesElement[0].TryGetProperty("message", out var messageElement) ||
                    !messageElement.TryGetProperty("content", out var contentElement) ||
                    contentElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException(
                        "The local llama.cpp response is missing choices[0].message.content.");
                }

                var timings = ReadServerTimings(envelope.RootElement);
                var metrics = new VisionModelRequestMetrics(
                    imageMetrics,
                    requestBytes.LongLength,
                    timer.Elapsed,
                    timings.ModelInferenceDuration,
                    timings.TokenGenerationDuration,
                    timings.PromptTokens,
                    timings.GeneratedTokens,
                    attempt);
                return ParseModelResponse(contentElement.GetString()!, metrics);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested &&
                timeout.IsCancellationRequested)
            {
                if (attempt < maximumAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new VisionModelRequestTimeoutException(
                    $"The local vision model exceeded its {_options.RequestTimeout} request time limit after {attempt} attempt(s).",
                    new VisionModelRequestMetrics(
                        imageMetrics,
                        requestBytes.LongLength,
                        timer.Elapsed,
                        null,
                        null,
                        null,
                        null,
                        attempt));
            }
            catch (HttpRequestException exception)
            {
                if (attempt < maximumAttempts && IsRetryable(exception.StatusCode))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                SetUnavailable($"The local llama.cpp vision endpoint rejected the request: {exception.Message}");
                throw;
            }
        }

        throw new InvalidOperationException("The local vision request retry loop exited unexpectedly.");
    }

    private void ValidateRequest(VisionModelRequest request)
    {
        if (request.EvidenceId == Guid.Empty ||
            request.SessionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Game) ||
            request.Frames is null ||
            request.Frames.Count is <= 0 ||
            request.Frames.Count > _options.MaximumFramesPerRequest)
        {
            throw new ArgumentException("The vision request metadata or frame count is invalid.", nameof(request));
        }

        var totalImageBytes = 0;
        VisionModelFrame? previousFrame = null;
        foreach (var frame in request.Frames)
        {
            if (frame is null ||
                frame.EvidenceId != request.EvidenceId ||
                frame.SessionId != request.SessionId ||
                frame.RecordingOffset < TimeSpan.Zero ||
                string.IsNullOrWhiteSpace(frame.MediaType) ||
                !string.Equals(frame.MediaType, "image/png", StringComparison.OrdinalIgnoreCase) ||
                frame.EncodedImage.Length is 0 ||
                frame.EncodedImage.Length > _options.MaximumImageBytes ||
                frame.EncodedImage.Length < PngSignature.Length ||
                !frame.EncodedImage.Span[..PngSignature.Length].SequenceEqual(PngSignature) ||
                frame.EncodedImage.Length < 24 ||
                !TryReadPngDimensions(frame.EncodedImage.Span, out var imageWidth, out var imageHeight) ||
                frame.Width > 0 && frame.Width != imageWidth ||
                frame.Height > 0 && frame.Height != imageHeight ||
                frame.OriginalWidth < 0 ||
                frame.OriginalHeight < 0 ||
                frame.OriginalWidth > 0 && frame.OriginalHeight <= 0 ||
                frame.OriginalHeight > 0 && frame.OriginalWidth <= 0 ||
                previousFrame is not null &&
                (frame.RecordingOffset <= previousFrame.RecordingOffset ||
                 frame.CapturedAtUtc <= previousFrame.CapturedAtUtc))
            {
                throw new InvalidDataException(
                    "The vision request contains invalid image data, timestamps, or evidence associations.");
            }

            totalImageBytes = checked(totalImageBytes + frame.EncodedImage.Length);
            if (totalImageBytes > _options.MaximumTotalImageBytes)
            {
                throw new InvalidDataException("The vision request exceeds its total image data limit.");
            }

            previousFrame = frame;
        }
    }

    private static VisionModelResponse ParseModelResponse(
        string content,
        VisionModelRequestMetrics metrics)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("events", out var eventsElement) ||
                eventsElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The model response must contain an events array.");
            }

            var events = new List<VisionModelEvent>(eventsElement.GetArrayLength());
            foreach (var eventElement in eventsElement.EnumerateArray())
            {
                if (eventElement.ValueKind != JsonValueKind.Object ||
                    !TryGetString(eventElement, "description", out var description) ||
                    !TryGetString(eventElement, "category", out var category) ||
                    !TryGetInt32(eventElement, "start_frame_index", out var startIndex) ||
                    !TryGetInt32(eventElement, "end_frame_index", out var endIndex) ||
                    !TryGetString(eventElement, "visible_evidence", out var visibleEvidence) ||
                    !TryGetDouble(eventElement, "confidence", out var confidence) ||
                    !TryGetString(eventElement, "uncertainty_notes", out var uncertaintyNotes))
                {
                    throw new InvalidDataException("A model event is missing required structured fields.");
                }

                events.Add(new VisionModelEvent(
                    description,
                    category,
                    startIndex,
                    endIndex,
                    visibleEvidence,
                    confidence,
                    uncertaintyNotes));
            }

            return new VisionModelResponse(events, metrics);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The local vision model returned malformed JSON.", exception);
        }
    }

    private static IReadOnlyList<VisionModelImageMetrics> CreateImageMetrics(
        IReadOnlyList<VisionModelFrame> frames)
    {
        var images = new VisionModelImageMetrics[frames.Count];
        for (var index = 0; index < frames.Count; index++)
        {
            var frame = frames[index];
            if (!TryReadPngDimensions(frame.EncodedImage.Span, out var width, out var height))
            {
                throw new InvalidDataException("A vision frame has invalid PNG dimension metadata.");
            }

            images[index] = new VisionModelImageMetrics(
                frame.OriginalWidth > 0 ? frame.OriginalWidth : width,
                frame.OriginalHeight > 0 ? frame.OriginalHeight : height,
                width,
                height,
                frame.EncodedImage.Length);
        }

        return images;
    }

    private static bool TryReadPngDimensions(ReadOnlySpan<byte> image, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (image.Length < 24 ||
            !image[..PngSignature.Length].SequenceEqual(PngSignature) ||
            !image.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(image.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(image.Slice(20, 4));
        return width > 0 && height > 0 && (long)width * height <= MaximumPixelCount;
    }

    private static ServerTimings ReadServerTimings(JsonElement root)
    {
        if (!root.TryGetProperty("timings", out var timings) ||
            timings.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        var promptMilliseconds = TryGetFiniteNonNegativeDouble(timings, "prompt_ms");
        var generationMilliseconds = TryGetFiniteNonNegativeDouble(timings, "predicted_ms");
        TimeSpan? modelDuration = promptMilliseconds is { } prompt &&
                                  generationMilliseconds is { } generation
            ? TimeSpan.FromMilliseconds(prompt + generation)
            : null;

        int? promptTokens = TryGetInt32(timings, "prompt_n", out var parsedPromptTokens)
            ? parsedPromptTokens
            : null;
        int? generatedTokens = TryGetInt32(timings, "predicted_n", out var parsedGeneratedTokens)
            ? parsedGeneratedTokens
            : null;
        return new ServerTimings(
            modelDuration,
            generationMilliseconds is { } value ? TimeSpan.FromMilliseconds(value) : null,
            promptTokens,
            generatedTokens);
    }

    private static double? TryGetFiniteNonNegativeDouble(JsonElement element, string propertyName) =>
        TryGetDouble(element, propertyName, out var value) && double.IsFinite(value) && value >= 0
            ? value
            : null;

    private static bool IsRetryable(HttpStatusCode? statusCode) =>
        statusCode is null ||
        (int)statusCode >= 500 ||
        statusCode is HttpStatusCode.RequestTimeout or (HttpStatusCode)429;

    private readonly record struct ServerTimings(
        TimeSpan? ModelInferenceDuration,
        TimeSpan? TokenGenerationDuration,
        int? PromptTokens,
        int? GeneratedTokens);

    internal static bool TryFindModel(JsonElement root, string? requestedModelName, out string modelId)
    {
        modelId = string.Empty;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var models) ||
            models.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var model in models.EnumerateArray())
        {
            if (TryGetString(model, "id", out var name) &&
                !string.IsNullOrWhiteSpace(name) &&
                (requestedModelName is null ||
                 ModelIdMatches(name, requestedModelName)))
            {
                modelId = name;
                return true;
            }
        }

        return false;
    }

    private static bool ModelIdMatches(string reportedModelId, string requestedModelName)
    {
        if (string.Equals(reportedModelId, requestedModelName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var reportedFileName = Path.GetFileName(reportedModelId);
        var requestedFileName = Path.GetFileName(requestedModelName);
        return !string.IsNullOrWhiteSpace(reportedFileName) &&
               string.Equals(reportedFileName, requestedFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static string CreatePrompt(VisionModelRequest request)
    {
        var timestamps = string.Join(
            Environment.NewLine,
            request.Frames.Select((frame, index) => string.Format(
                CultureInfo.InvariantCulture,
                "Frame {0}: recording offset {1:c}; capture time {2:O}.",
                index,
                frame.RecordingOffset,
                frame.CapturedAtUtc)));

        return
            $"Review these selected gameplay frames from {request.Game}. Evidence ID: {request.EvidenceId}; " +
            $"session ID: {request.SessionId}.{Environment.NewLine}{timestamps}{Environment.NewLine}" +
            "Describe only activity visibly supported by the supplied images. Do not infer intent, rule violations, " +
            "or cheating. If no defensible visual event is present, return an empty events array. " +
            "For each event, use start_frame_index and end_frame_index from this list, state the visible evidence, " +
            "give confidence from 0 to 1, and include uncertainty notes. Never invent timestamps or evidence.";
    }

    private static JsonElement CreateResponseSchema()
    {
        var categoryNames = Enum.GetNames<GameplayObservationCategory>();
        var schema = new
        {
            type = "object",
            properties = new
            {
                events = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            description = new { type = "string" },
                            category = new { type = "string", @enum = categoryNames },
                            start_frame_index = new { type = "integer" },
                            end_frame_index = new { type = "integer" },
                            visible_evidence = new { type = "string" },
                            confidence = new { type = "number", minimum = 0, maximum = 1 },
                            uncertainty_notes = new { type = "string" }
                        },
                        required = new[]
                        {
                            "description",
                            "category",
                            "start_frame_index",
                            "end_frame_index",
                            "visible_evidence",
                            "confidence",
                            "uncertainty_notes"
                        },
                        additionalProperties = false
                    }
                }
            },
            required = new[] { "events" },
            additionalProperties = false
        };
        return JsonSerializer.SerializeToElement(schema, JsonOptions);
    }

    internal static async Task<byte[]> ReadLimitedContentAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximumBytes)
        {
            throw new InvalidDataException("The local vision response exceeded its size limit.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int bytesRead;
            while ((bytesRead = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (output.Length + bytesRead > maximumBytes)
                {
                    throw new InvalidDataException("The local vision response exceeded its size limit.");
                }

                await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            }

            return output.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String ||
            property.GetString() is not { } parsed)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryGetInt32(JsonElement element, string propertyName, out int value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out value);
    }

    private static bool TryGetDouble(JsonElement element, string propertyName, out double value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.Number &&
            property.TryGetDouble(out value);
    }

    private static void ValidateOptions(LlamaCppVisionModelOptions options)
    {
        if (options.Endpoint is null ||
            !options.Endpoint.IsAbsoluteUri ||
            (options.Endpoint.Scheme != Uri.UriSchemeHttp && options.Endpoint.Scheme != Uri.UriSchemeHttps) ||
            !options.Endpoint.IsLoopback ||
            options.ModelName is { } modelName && string.IsNullOrWhiteSpace(modelName) ||
            options.MaximumFramesPerRequest is <= 0 or > 2 ||
            options.MaximumImageBytes is <= 0 or > MaximumAllowedImageBytes ||
            options.MaximumTotalImageBytes < options.MaximumImageBytes ||
            options.MaximumTotalImageBytes > MaximumAllowedTotalImageBytes ||
            options.MaximumResponseBytes is <= 0 or > MaximumAllowedResponseBytes ||
            options.MaximumRequestRetries is < 0 or > 3 ||
            options.MaximumOutputTokens is <= 0 or > 1024 ||
            options.RequestTimeout <= TimeSpan.Zero ||
            options.RequestTimeout > TimeSpan.FromMinutes(30))
        {
            throw new ArgumentException("The local llama.cpp model options are invalid.", nameof(options));
        }
    }

    private void SetUnavailable(string reason)
    {
        var changed = _isAvailable || _loadedModelId is not null || _unavailableReason != reason;
        _isAvailable = false;
        _loadedModelId = null;
        _unavailableReason = reason;
        if (changed)
        {
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SetAvailable(string modelId)
    {
        var changed = !_isAvailable ||
                      !string.Equals(_loadedModelId, modelId, StringComparison.Ordinal) ||
                      _unavailableReason is not null;
        _isAvailable = true;
        _loadedModelId = modelId;
        _unavailableReason = null;
        if (changed)
        {
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void MarkUnavailable(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        SetUnavailable(reason);
    }
}
