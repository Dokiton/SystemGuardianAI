using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using SystemGuardian.Core.Models;
using SystemGuardian.Core.Services;

namespace SystemGuardian.Desktop.ViewModels;

public partial class DashboardViewModel : ObservableObject
{
    private const int ChartPoints = 60;

    private readonly ObservableCollection<ObservableValue> _cpuTemp = new();
    private readonly ObservableCollection<ObservableValue> _gpuTemp = new();
    private readonly ObservableCollection<ObservableValue> _cpuLoad = new();
    private readonly ObservableCollection<ObservableValue> _gpuLoad = new();
    private readonly ObservableCollection<ObservableValue> _ramLoad = new();

    private readonly ProcessOptimizerService _optimizer;
    private readonly StressTestService _stress;
    private readonly bool _pawnIoInstalled = HardwareMonitorService.IsPawnIoInstalled;

    [ObservableProperty] private string _cpuLoadText = "—";
    [ObservableProperty] private string _cpuTempText = "—";
    [ObservableProperty] private string _cpuTempCaption = "Температура";
    [ObservableProperty] private string _cpuTempHint = "";
    [ObservableProperty] private string _gpuLoadText = "—";
    [ObservableProperty] private string _gpuTempText = "—";
    [ObservableProperty] private string _ramText = "—";
    [ObservableProperty] private string _ramPercentText = "—";
    [ObservableProperty] private string _activeProfileText = "Нет активного профиля — ожидаю запуск приложения из авто-профилей";
    [ObservableProperty] private bool _isProfileActive;
    [ObservableProperty] private string _hardwareText = "Определяю железо…";
    [ObservableProperty] private string _memoryStatus = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TrimMemoryCommand))]
    private bool _isTrimming;

    // ---- Alert stress test
    public int[] StressDurations { get; } = [30, 60, 120, 300];
    [ObservableProperty] private int _stressDurationSeconds = 60;
    [ObservableProperty] private bool _useTestThreshold = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStressStatus))]
    private string _stressStatus = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartStressTestCommand), nameof(StopStressTestCommand))]
    private bool _isStressIdle = true;

    public bool HasStressStatus => StressStatus.Length > 0;

    public ObservableCollection<ProcessInfoItem> TopProcesses { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    public ISeries[] TempSeries { get; }
    public ISeries[] LoadSeries { get; }
    public Axis[] XAxes { get; } = [new Axis { IsVisible = false }];
    public Axis[] TempYAxes { get; } = [MakeYAxis(20, 105, "°C")];
    public Axis[] LoadYAxes { get; } = [MakeYAxis(0, 100, "%")];
    public SolidColorPaint LegendPaint { get; } = new(SKColors.LightGray);

    public DashboardViewModel(HardwareMonitorService hardware, ProcessOptimizerService optimizer, TelegramAlertService telegram, TelegramBotService bot,
        StressTestService stress)
    {
        _optimizer = optimizer;
        _stress = stress;
        // The test can also be started from the Telegram bot: keep the buttons in sync with the service.
        stress.StateChanged += () => OnUi(() => IsStressIdle = !stress.IsRunning);

        TempSeries =
        [
            Line("CPU °C", _cpuTemp, SKColor.Parse("#FF7043")),
            Line("GPU °C", _gpuTemp, SKColor.Parse("#42A5F5")),
        ];
        LoadSeries =
        [
            Line("CPU %", _cpuLoad, SKColor.Parse("#FF7043")),
            Line("GPU %", _gpuLoad, SKColor.Parse("#42A5F5")),
            Line("RAM %", _ramLoad, SKColor.Parse("#66BB6A")),
        ];

        hardware.MetricsUpdated += m => OnUi(() => Apply(m));
        // WMI can take a second: never on the UI thread.
        Task.Run(() => hardware.HardwareDescription).ContinueWith(t => OnUi(() => HardwareText = t.IsCompletedSuccessfully ? t.Result : ""));
        optimizer.ProcessesSampled += p =>
        {
            var top = p.OrderByDescending(x => x.CpuPercent).ThenByDescending(x => x.MemoryMb).Take(15).ToList();
            OnUi(() =>
            {
                TopProcesses.Clear();
                foreach (var item in top) TopProcesses.Add(item);
            });
        };
        optimizer.Log += AddLog;
        optimizer.ProfileActivated += _ => OnUi(UpdateProfileText);
        optimizer.SessionEnded += _ => OnUi(UpdateProfileText);
        telegram.Log += AddLog;
        bot.Log += AddLog;
    }

    [RelayCommand(CanExecute = nameof(IsStressIdle))]
    private async Task StartStressTestAsync()
    {
        StressStatus = "Запускаю нагрузку на все ядра CPU…";
        var result = await _stress.RunAsync(TimeSpan.FromSeconds(StressDurationSeconds), UseTestThreshold,
            progress => OnUi(() => StressStatus = progress));
        StressStatus = result;
        AddLog("Стресс-тест: " + result);
    }

    private bool CanStopStress() => !IsStressIdle;

    [RelayCommand(CanExecute = nameof(CanStopStress))]
    private void StopStressTest() => _stress.Stop();

    private bool CanTrim() => !IsTrimming;

    [RelayCommand(CanExecute = nameof(CanTrim))]
    private async Task TrimMemoryAsync()
    {
        IsTrimming = true;
        MemoryStatus = "Очищаю рабочие наборы фоновых процессов…";
        try
        {
            var (count, freedMb) = await Task.Run(_optimizer.TrimBackgroundMemory);
            MemoryStatus = $"Готово: {count} процесс(ов), ~{freedMb:F0} MB";
        }
        catch (Exception ex)
        {
            MemoryStatus = $"Ошибка: {ex.Message}";
        }
        finally
        {
            IsTrimming = false;
        }
    }

    private void Apply(HardwareMetrics m)
    {
        CpuLoadText = Fmt(m.CpuLoadPercent, "%");
        CpuTempText = Fmt(m.CpuTempCelsius, "°C");
        CpuTempCaption = m.IsCpuTempApproximate ? "Температура (ACPI)" : "Температура";
        CpuTempHint = m.CpuTempSource switch
        {
            "acpi" => _pawnIoInstalled
                ? "Приблизительно — по тепловой зоне ноутбука"
                : "Приблизительно — по тепловой зоне. Для точной t° ядер установите драйвер PawnIO",
            null => _pawnIoInstalled
                ? "Датчик CPU недоступен — запустите от имени администратора"
                : "Датчик CPU недоступен: установите драйвер PawnIO и запустите от имени администратора",
            _ => "",
        };
        GpuLoadText = Fmt(m.GpuLoadPercent, "%");
        GpuTempText = Fmt(m.GpuTempCelsius, "°C");
        RamText = $"{m.RamUsedGb:F1} / {m.RamTotalGb:F1} GB";
        RamPercentText = $"{m.RamUsedPercent:F0} %";

        Push(_cpuTemp, m.CpuTempCelsius);
        Push(_gpuTemp, m.GpuTempCelsius);
        Push(_cpuLoad, m.CpuLoadPercent);
        Push(_gpuLoad, m.GpuLoadPercent);
        Push(_ramLoad, m.RamUsedPercent);
    }

    private void UpdateProfileText()
    {
        var p = _optimizer.ActiveProfile;
        IsProfileActive = p != null;
        ActiveProfileText = p == null
            ? "Нет активного профиля — ожидаю запуск приложения из авто-профилей"
            : $"Активен профиль «{p.ProfileName}» ({p.TargetExecutableName})";
    }

    private void AddLog(string line) => OnUi(() =>
    {
        LogLines.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
        while (LogLines.Count > 200) LogLines.RemoveAt(LogLines.Count - 1);
    });

    private static void Push(ObservableCollection<ObservableValue> values, double? v)
    {
        values.Add(new ObservableValue(v));
        if (values.Count > ChartPoints) values.RemoveAt(0);
    }

    private static string Fmt(float? v, string unit) => v is float f ? $"{f:F0} {unit}" : "н/д";

    private static LineSeries<ObservableValue> Line(string name, ObservableCollection<ObservableValue> values, SKColor color) => new()
    {
        Name = name,
        Values = values,
        GeometrySize = 0,
        Fill = null,
        LineSmoothness = 0.4,
        Stroke = new SolidColorPaint(color, 2),
    };

    private static Axis MakeYAxis(double min, double max, string unit) => new()
    {
        MinLimit = min,
        MaxLimit = max,
        Labeler = v => $"{v:F0}{unit}",
        LabelsPaint = new SolidColorPaint(SKColors.Gray),
        SeparatorsPaint = new SolidColorPaint(new SKColor(255, 255, 255, 25)),
        TextSize = 11,
    };

    internal static void OnUi(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }
}
