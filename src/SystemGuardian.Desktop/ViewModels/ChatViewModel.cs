using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SystemGuardian.Core.Services;

namespace SystemGuardian.Desktop.ViewModels;

public partial class ChatEntry : ObservableObject
{
    public required string Author { get; init; }
    public bool IsUser { get; init; }
    [ObservableProperty] private string _text = "";
}

public partial class ChatViewModel : ObservableObject
{
    private readonly AiAnalystService _ai;
    private CancellationTokenSource? _cts;

    public ObservableCollection<ChatEntry> Messages { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _input = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(StopCommand))]
    private bool _isBusy;

    public ChatViewModel(AiAnalystService ai)
    {
        _ai = ai;
    }

    private bool CanSend() => !IsBusy && !string.IsNullOrWhiteSpace(Input);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var question = Input.Trim();
        Input = "";
        Messages.Add(new ChatEntry { Author = "Вы", IsUser = true, Text = question });
        var answer = new ChatEntry { Author = "ИИ-диагност", Text = "…" };
        Messages.Add(answer);

        IsBusy = true;
        _cts = new CancellationTokenSource();
        try
        {
            var first = true;
            await foreach (var chunk in _ai.ChatWithToolsAsync(question, _cts.Token))
            {
                answer.Text = first ? chunk : answer.Text + chunk;
                first = false;
            }
            if (first) answer.Text = "(пустой ответ)";
        }
        catch (OperationCanceledException)
        {
            answer.Text += "\n[остановлено]";
        }
        catch (Exception ex)
        {
            answer.Text = $"Ошибка: {AiErrors.Describe(ex)}";
        }
        finally
        {
            IsBusy = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private bool CanStop() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private void Clear()
    {
        if (IsBusy) return;
        Messages.Clear();
        _ai.ClearChat();
    }
}
