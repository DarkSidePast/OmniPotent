using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheaterWatch.App.Services;

public sealed record LocalChatRequestMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

public sealed class LocalChatClient(HttpClient httpClient)
{
    private const string Endpoint = "http://127.0.0.1:8080/v1/chat/completions";

    public async Task SendAsync(
        IReadOnlyList<LocalChatRequestMessage> messages,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new
            {
                model = "gpt-3.5-turbo",
                messages,
                stream = true
            })
        };
        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            if (detail.Length > 300)
            {
                detail = $"{detail[..300]}...";
            }

            throw new HttpRequestException(
                $"llama.cpp returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {detail}".Trim(),
                null,
                response.StatusCode);
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(responseStream);
        var receivedContent = false;
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                break;
            }

            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("llama.cpp returned an invalid streaming response.");
            }

            if (root.TryGetProperty("error", out var error))
            {
                var message = error.ValueKind == JsonValueKind.Object &&
                              error.TryGetProperty("message", out var errorMessage)
                    ? errorMessage.ToString()
                    : error.ToString();
                throw new InvalidDataException(
                    string.IsNullOrWhiteSpace(message)
                        ? "llama.cpp returned an error while generating a response."
                        : $"llama.cpp returned an error: {message}");
            }

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            if (choice.ValueKind != JsonValueKind.Object ||
                !choice.TryGetProperty("delta", out var delta) ||
                delta.ValueKind != JsonValueKind.Object ||
                !delta.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = content.GetString();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            receivedContent = true;
            progress?.Report(text);
        }

        if (!receivedContent)
        {
            throw new InvalidDataException("llama.cpp completed without returning response text.");
        }
    }
}
