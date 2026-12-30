using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CheaterWatch.App.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CheaterWatch.App.ViewModels;

public sealed class LocalChatViewModel : ObservableObject
{
    private readonly LocalChatClient _client;
    private readonly CancellationToken _applicationStopping;
    private readonly ILogger<LocalChatViewModel> _logger;
    private CancellationTokenSource? _activeGeneration;
    private string _inputText = string.Empty;
    private string? _errorMessage;
    private bool _isGenerating;

    public LocalChatViewModel(
        LocalChatClient client,
        IHostApplicationLifetime applicationLifetime,
        ILogger<LocalChatViewModel> logger)
    {
        _client = client;
        _applicationStopping = applicationLifetime.ApplicationStopping;
        _logger = logger;

        SendCommand = new AsyncCommand(_ => SendAsync(), _ => CanSend);
        StopCommand = new AsyncCommand(
            _ =>
            {
                _activeGeneration?.Cancel();
                return Task.CompletedTask;
            },
            _ => IsGenerating);
        ClearCommand = new AsyncCommand(
            _ =>
            {
                ClearConversation();
                return Task.CompletedTask;
            });
    }

    public ObservableCollection<LocalChatMessageViewModel> Messages { get; } = [];

    public AsyncCommand SendCommand { get; }
    public AsyncCommand StopCommand { get; }
    public AsyncCommand ClearCommand { get; }

    public string InputText
    {
        get => _inputText;
        set
        {
            if (SetProperty(ref _inputText, value))
            {
                OnPropertyChanged(nameof(CanSend));
                SendCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasMessages => Messages.Count > 0;
    public bool CanSend => !IsGenerating && !string.IsNullOrWhiteSpace(InputText);

    public bool IsGenerating
    {
        get => _isGenerating;
        private set
        {
            if (SetProperty(ref _isGenerating, value))
            {
                OnPropertyChanged(nameof(CanSend));
                SendCommand.NotifyCanExecuteChanged();
                StopCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private async Task SendAsync()
    {
        var prompt = InputText.Trim();
        if (prompt.Length == 0 || IsGenerating)
        {
            return;
        }

        InputText = string.Empty;
        ErrorMessage = null;

        Messages.Add(new LocalChatMessageViewModel("user", true, prompt));
        var response = new LocalChatMessageViewModel("assistant", false, string.Empty);
        Messages.Add(response);
        OnPropertyChanged(nameof(HasMessages));

        var requestMessages = Messages
            .Take(Messages.Count - 1)
            .Select(message => new LocalChatRequestMessage(message.Role, message.Content))
            .ToArray();

        using var generation = CancellationTokenSource.CreateLinkedTokenSource(_applicationStopping);
        _activeGeneration = generation;
        IsGenerating = true;
        try
        {
            var progress = new Progress<string>(response.Append);
            await _client.SendAsync(requestMessages, progress, generation.Token);
        }
        catch (OperationCanceledException) when (generation.IsCancellationRequested)
        {
            _logger.LogInformation("Local chat generation was cancelled");
            RemoveEmptyResponse(response);
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "Unable to contact the local chat server");
            ErrorMessage =
                $"Could not reach llama.cpp at 127.0.0.1:8080. Start the local server and try again. {exception.Message}";
            RemoveEmptyResponse(response);
        }
        catch (InvalidDataException exception)
        {
            _logger.LogWarning(exception, "The local chat server returned an invalid response");
            ErrorMessage = exception.Message;
            RemoveEmptyResponse(response);
        }
        catch (System.Text.Json.JsonException exception)
        {
            _logger.LogWarning(exception, "The local chat server returned malformed streaming data");
            ErrorMessage = "The response from llama.cpp was malformed. Please try again.";
            RemoveEmptyResponse(response);
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "The local chat response stream failed");
            ErrorMessage = "The response from llama.cpp was interrupted. Please try again.";
            RemoveEmptyResponse(response);
        }
        finally
        {
            _activeGeneration = null;
            IsGenerating = false;
        }
    }

    private void ClearConversation()
    {
        _activeGeneration?.Cancel();
        InputText = string.Empty;
        ErrorMessage = null;
        Messages.Clear();
        OnPropertyChanged(nameof(HasMessages));
    }

    private void RemoveEmptyResponse(LocalChatMessageViewModel response)
    {
        if (string.IsNullOrEmpty(response.Content))
        {
            Messages.Remove(response);
            OnPropertyChanged(nameof(HasMessages));
        }
    }
}

public sealed class LocalChatMessageViewModel(string role, bool isUser, string content) : ObservableObject
{
    private string _content = content;

    public string Role { get; } = role;
    public bool IsUser { get; } = isUser;
    public string Label => IsUser ? "You" : "Assistant";

    public string Content
    {
        get => _content;
        private set => SetProperty(ref _content, value);
    }

    public void Append(string text) => Content += text;
}
