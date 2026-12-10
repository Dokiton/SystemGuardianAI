using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SystemGuardian.Core.Models;
using SystemGuardian.Core.Services;

namespace SystemGuardian.Desktop.ViewModels;

public partial class SessionsViewModel : ObservableObject
{
    private readonly Database _db;
    private readonly AiAnalystService _ai;
    private readonly SettingsService _settings;

    public ObservableCollection<SessionSummary> Sessions { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand))]
    private SessionSummary? _selectedSession;

    [ObservableProperty] private string _detailsText = "";
    [ObservableProperty] private string _analysisText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeCommand))]
    private bool _isBusy;

    public SessionsViewModel(Database db, AiAnalystService ai, SettingsService settings, ProcessOptimizerService optimizer)
    {
        _db = db;
        _ai = ai;
        _settings = settings;

        optimizer.SessionEnded += summary => DashboardViewModel.OnUi(() =>
        {
            Refresh();
            SelectedSession = Sessions.FirstOrDefault(s => s.Id == summary.Id);
            if (_settings.Current.AutoAnalyzeSessions && SelectedSession != null)
                AnalyzeCommand.Execute(null);
        });

        Refresh();
    }

    [RelayCommand]
    private void Refresh()
    {
        Sessions.Clear();
        foreach (var s in _db.GetSessions()) Sessions.Add(s);
    }

    partial void OnSelectedSessionChanged(SessionSummary? value)
    {
        AnalysisText = "";
        DetailsText = value == null ? "" : Describe(value);
    }

    private static string Describe(SessionSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{s.AppName}: {s.StartTime:g} — {s.EndTime:t} ({s.Duration:hh\\:mm\\:ss})");
        sb.AppendLine($"CPU: ср. {Fmt(s.AvgCpuTemp)}, макс. {Fmt(s.MaxCpuTemp)}");
        sb.AppendLine($"GPU: ср. {Fmt(s.AvgGpuTemp)}, макс. {Fmt(s.MaxGpuTemp)}");
        sb.AppendLine($"Пик RAM: {s.PeakRamPercent:F0}%");
        sb.AppendLine().AppendLine("Топ потребителей ресурсов:");
        var hogs = JsonSerializer.Deserialize<List<ResourceHog>>(s.TopResourceHogsJson) ?? [];
        foreach (var h in hogs)
            sb.AppendLine($" • {h.Name}: CPU ср. {h.AvgCpuPercent:F1}% / макс. {h.MaxCpuPercent:F1}%, RAM до {h.MaxMemoryMb:F0} MB");
        return sb.ToString();
    }

    private static string Fmt(double? t) => t is double v ? $"{v:F0}°C" : "н/д";

    private bool CanAnalyze() => SelectedSession != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAnalyze))]
    private async Task AnalyzeAsync()
    {
        if (SelectedSession is not { } session) return;
        IsBusy = true;
        AnalysisText = "ИИ анализирует сессию…";
        try
        {
            var result = await _ai.AnalyzeSessionAsync(session);
            AnalysisText = result.ToString();
        }
        catch (Exception ex)
        {
            AnalysisText = $"Ошибка ИИ: {AiErrors.Describe(ex)}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
