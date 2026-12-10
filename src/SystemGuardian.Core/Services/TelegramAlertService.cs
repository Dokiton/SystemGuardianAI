using Telegram.Bot;
using Telegram.Bot.Types;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// Sends a Telegram message when CPU or GPU temperature stays above its threshold for a few
/// consecutive seconds. Each sensor has its own cooldown so the chat is not spammed.
/// </summary>
public sealed class TelegramAlertService : IDisposable
{
    private const int SecondsAboveThreshold = 3;

    private readonly SettingsService _settings;
    private readonly HardwareMonitorService _hardware;

    private TelegramBotClient? _client;
    private string? _clientToken;

    private int _cpuHotSeconds, _gpuHotSeconds;
    private DateTime _lastCpuAlert = DateTime.MinValue, _lastGpuAlert = DateTime.MinValue;

    public event Action<string>? Log;

    /// <summary>Raised after an alert was actually delivered: (sensor, temperature, sent by the stress-test threshold).</summary>
    public event Action<string, float, bool>? AlertSent;

    /// <summary>Raised when an alert should have been sent but Telegram rejected it: (error, was a stress-test alert).</summary>
    public event Action<string, bool>? AlertFailed;

    /// <summary>
    /// Stress-test mode: a temporary CPU threshold that replaces the configured one and ignores the cooldown,
    /// so the full alert path can be verified without heating the CPU to the real threshold. Null = normal mode.
    /// </summary>
    public double? CpuThresholdOverride { get; set; }

    public TelegramAlertService(SettingsService settings, HardwareMonitorService hardware)
    {
        _settings = settings;
        _hardware = hardware;
        _hardware.MetricsUpdated += OnMetrics;
    }

    private void OnMetrics(HardwareMetrics m)
    {
        var s = _settings.Current;
        if (!s.TelegramEnabled) return;

        Check("CPU", m.CpuTempCelsius, CpuThresholdOverride ?? s.CpuTempThreshold, ref _cpuHotSeconds, ref _lastCpuAlert, s, m,
            isTest: CpuThresholdOverride != null);
        Check("GPU", m.GpuTempCelsius, s.GpuTempThreshold, ref _gpuHotSeconds, ref _lastGpuAlert, s, m);
    }

    private void Check(string sensor, float? value, double threshold, ref int hotSeconds, ref DateTime lastAlert, AppSettings s, HardwareMetrics m,
        bool isTest = false)
    {
        if (value is not float temp || temp < threshold)
        {
            hotSeconds = 0;
            return;
        }

        hotSeconds++;
        if (hotSeconds < SecondsAboveThreshold) return;
        if (!isTest && DateTime.Now - lastAlert < TimeSpan.FromMinutes(Math.Max(1, s.AlertCooldownMinutes))) return;

        if (isTest) CpuThresholdOverride = null; // one alert per test run; real cooldown stays untouched
        else lastAlert = DateTime.Now;
        hotSeconds = 0;
        var text = (isTest ? "🧪 Стресс-тест (тестовый порог)\n" : "") +
                   $"🔥 SystemGuardian: {sensor} {temp:F0}°C (порог {threshold:F0}°C)\n" +
                   $"CPU: {Fmt(m.CpuLoadPercent, "%")} / {Fmt(m.CpuTempCelsius, "°C")}\n" +
                   $"GPU: {Fmt(m.GpuLoadPercent, "%")} / {Fmt(m.GpuTempCelsius, "°C")}\n" +
                   $"RAM: {m.RamUsedGb:F1} / {m.RamTotalGb:F1} GB\n" +
                   $"{m.Timestamp:HH:mm:ss}";
        _ = SendSafeAsync(text, sensor, temp, isTest);
    }

    private static string Fmt(float? v, string unit) => v is float f ? $"{f:F0}{unit}" : "—";

    private async Task SendSafeAsync(string text, string sensor, float temp, bool isTest)
    {
        try
        {
            await SendAsync(text);
            Log?.Invoke($"Telegram-алерт отправлен: {sensor} {temp:F0}°C");
            AlertSent?.Invoke(sensor, temp, isTest);
        }
        catch (Exception ex)
        {
            var message = AiErrors.Describe(ex).Replace("API-ключ", "Токен бота");
            Log?.Invoke($"Telegram: ошибка отправки — {message}");
            AlertFailed?.Invoke(message, isTest);
        }
    }

    /// <summary>Sends a message with the current settings. Throws on misconfiguration so the UI can show the error.</summary>
    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        var s = _settings.Current;
        if (string.IsNullOrWhiteSpace(s.TelegramBotToken) || string.IsNullOrWhiteSpace(s.TelegramChatId))
            throw new InvalidOperationException("Не заданы токен бота или Chat ID");

        if (_client == null || _clientToken != s.TelegramBotToken)
        {
            _client = new TelegramBotClient(s.TelegramBotToken);
            _clientToken = s.TelegramBotToken;
        }

        ChatId chat = long.TryParse(s.TelegramChatId, out var id) ? new ChatId(id) : new ChatId(s.TelegramChatId);
        await _client.SendMessage(chat, text, cancellationToken: ct);
    }

    public void Dispose() => _hardware.MetricsUpdated -= OnMetrics;
}
