namespace SystemGuardian.Desktop.ViewModels;

/// <summary>"ИИ-Диагност" page: past sessions on the left, tool-calling chat on the right.</summary>
public sealed class DiagnosticsViewModel(SessionsViewModel sessions, ChatViewModel chat)
{
    public SessionsViewModel Sessions { get; } = sessions;
    public ChatViewModel Chat { get; } = chat;
}
