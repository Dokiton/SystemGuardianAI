using System.Diagnostics;

namespace SystemGuardian.Core.Services;

/// <summary>
/// CPU stress test that verifies the whole temperature-alert path (sensor → threshold → Telegram).
/// Loads every logical core, watches the temperature and stops on its own when the alert is delivered,
/// when time runs out, when the user cancels, or when the CPU reaches <see cref="SafetyLimitCelsius"/>.
/// </summary>
public sealed class StressTestService
{
    /// <summary>Hard stop regardless of thresholds — protects laptops with weak cooling.</summary>
    public const double SafetyLimitCelsius = 95;

    /// <summary>Test threshold = current CPU temperature + this many degrees.</summary>
    public const double TestThresholdDelta = 5;

    private readonly HardwareMonitorService _hardware;
    private readonly TelegramAlertService _alerts;
    private readonly SettingsService _settings;
    private CancellationTokenSource? _cts;

    public StressTestService(HardwareMonitorService hardware, TelegramAlertService alerts, SettingsService settings)
    {
        _hardware = hardware;
        _alerts = alerts;
        _settings = settings;
    }

    public bool IsRunning => _cts != null;

    /// <summary>Raised on start and stop (on a background thread).</summary>
    public event Action? StateChanged;

    public void Stop() => _cts?.Cancel();

    /// <summary>Checks whether an alert can be delivered at all. Null = ready.</summary>
    public string? Precheck()
    {
        var s = _settings.Current;
        if (!s.TelegramEnabled) return "Алерты выключены: включите «Отправлять алерты в Telegram» в настройках";
        if (string.IsNullOrWhiteSpace(s.TelegramBotToken) || string.IsNullOrWhiteSpace(s.TelegramChatId))
            return "Не заданы токен бота или Chat ID в настройках";
        if (_hardware.Latest?.CpuTempCelsius == null)
            return HardwareMonitorService.IsPawnIoInstalled
                ? "Температура CPU недоступна — запустите SystemGuardian от имени администратора"
                : "Температура CPU недоступна: не установлен драйвер PawnIO (нужен LibreHardwareMonitor для датчиков CPU)";
        return null;
    }

    /// <param name="useTestThreshold">
    /// true: threshold = current temperature + 5 °C (safe, fast). false: the real threshold from settings.
    /// </param>
    /// <param name="progress">Receives a one-line status every second.</param>
    /// <returns>Human readable result.</returns>
    public async Task<string> RunAsync(TimeSpan duration, bool useTestThreshold, Action<string>? progress = null)
    {
        if (IsRunning) return "Стресс-тест уже идёт";
        if (Precheck() is { } problem) return "❌ " + problem;

        var startTemp = _hardware.Latest!.CpuTempCelsius!.Value;
        var configured = _settings.Current.CpuTempThreshold;
        var threshold = useTestThreshold ? Math.Round(startTemp + TestThresholdDelta) : configured;
        if (threshold >= SafetyLimitCelsius)
            return $"❌ Порог {threshold:F0}°C не ниже защитного предела {SafetyLimitCelsius:F0}°C — тест не запущен. " +
                   "Включите «тестовый порог» или снизьте порог CPU в настройках.";

        var cts = new CancellationTokenSource();
        _cts = cts;
        string? sentAt = null, failed = null;
        // Only react to the alert produced by this run (test threshold) or, in real-threshold mode, to a normal CPU alert.
        // Otherwise a normal alert still in flight from before the run could be mistaken for ours.
        void OnSent(string sensor, float t, bool isTest)
        {
            if (sensor == "CPU" && isTest == useTestThreshold) { sentAt = $"{t:F0}°C"; cts.Cancel(); }
        }
        void OnFailed(string error, bool isTest)
        {
            if (isTest == useTestThreshold) { failed = error; cts.Cancel(); }
        }
        _alerts.AlertSent += OnSent;
        _alerts.AlertFailed += OnFailed;
        if (useTestThreshold) _alerts.CpuThresholdOverride = threshold;
        StateChanged?.Invoke();

        var workers = StartWorkers(cts.Token);
        var sw = Stopwatch.StartNew();
        float maxTemp = startTemp;
        var safetyStop = false;
        try
        {
            while (!cts.IsCancellationRequested && sw.Elapsed < duration)
            {
                try { await Task.Delay(1000, cts.Token); } catch (OperationCanceledException) { break; }

                var m = _hardware.Latest;
                if (m?.CpuTempCelsius is float t)
                {
                    maxTemp = Math.Max(maxTemp, t);
                    if (t >= SafetyLimitCelsius)
                    {
                        safetyStop = true;
                        break;
                    }
                }
                var left = duration - sw.Elapsed;
                progress?.Invoke($"🔥 Нагрузка {Fmt(m?.CpuLoadPercent, "%")} · CPU {Fmt(m?.CpuTempCelsius, "°C")} " +
                                 $"(порог {threshold:F0}°C, макс {maxTemp:F0}°C) · осталось {Math.Max(0, left.TotalSeconds):F0} с");
            }
        }
        finally
        {
            cts.Cancel();
            foreach (var w in workers) w.Join(2000);
            _alerts.CpuThresholdOverride = null;
            _alerts.AlertSent -= OnSent;
            _alerts.AlertFailed -= OnFailed;
            _cts = null;
            cts.Dispose();
            StateChanged?.Invoke();
        }

        var elapsed = $"{sw.Elapsed.TotalSeconds:F0} с";
        if (sentAt != null)
            return $"✅ Алерт отправлен в Telegram через {elapsed} при CPU {sentAt} (порог {threshold:F0}°C). Цепочка алертов работает.";
        if (failed != null)
            return $"❌ Порог достигнут, но Telegram не принял сообщение: {failed}";
        if (safetyStop)
            return $"⚠️ Тест остановлен защитой: CPU дошёл до {maxTemp:F0}°C (предел {SafetyLimitCelsius:F0}°C). Алерт не успел отправиться.";
        if (sw.Elapsed < duration)
            return $"⏹ Тест остановлен через {elapsed}. Макс. CPU {maxTemp:F0}°C, порог {threshold:F0}°C.";
        return $"⏱ Время вышло ({elapsed}): CPU дошёл до {maxTemp:F0}°C, порог {threshold:F0}°C не был превышен 3 секунды подряд. " +
               (useTestThreshold ? "Охлаждение справляется — попробуйте тест подольше." : "Включите «тестовый порог», чтобы проверить алерт без перегрева.");
    }

    /// <summary>One busy thread per logical core. BelowNormal priority keeps the UI and the game responsive.</summary>
    private static List<Thread> StartWorkers(CancellationToken ct)
    {
        var threads = new List<Thread>();
        for (var i = 0; i < Environment.ProcessorCount; i++)
        {
            var t = new Thread(() =>
            {
                double x = 1.0001;
                while (!ct.IsCancellationRequested)
                {
                    for (var k = 0; k < 200_000; k++)
                        x = Math.Sqrt(x * x + k) * 0.5 + Math.Sin(x);
                }
                GC.KeepAlive(x);
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"StressTest-{i}",
            };
            t.Start();
            threads.Add(t);
        }
        return threads;
    }

    private static string Fmt(float? v, string unit) => v is float f ? $"{f:F0}{unit}" : "н/д";
}
