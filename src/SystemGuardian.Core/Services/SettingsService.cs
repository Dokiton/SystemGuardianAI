using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// Loads/saves <see cref="AppSettings"/> as JSON in %LocalAppData%\SystemGuardian.
/// Secrets (bot token, API key) are encrypted with DPAPI for the current Windows user.
/// Defaults can be shipped next to the exe in appsettings.json.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _userPath = Path.Combine(AppPaths.DataDirectory, "settings.json");
    private readonly string _defaultsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public AppSettings Current { get; private set; }

    public event Action<AppSettings>? Changed;

    public SettingsService()
    {
        Current = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_userPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_userPath), Json) ?? new AppSettings();
                s.TelegramBotToken = Unprotect(s.TelegramBotToken);
                foreach (var ai in s.AiProviderSettings.Values)
                    ai.ApiKey = Unprotect(ai.ApiKey);
                MigrateLegacyAi(s);
                return s;
            }
            if (File.Exists(_defaultsPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_defaultsPath), Json) ?? new AppSettings();
                MigrateLegacyAi(s);
                return s;
            }
        }
        catch
        {
            // Corrupted file: fall back to defaults instead of crashing on startup.
        }
        return new AppSettings();
    }

    /// <summary>Old files had a single AiEndpoint/AiModel/AiApiKey: move them into the per-provider dictionary.</summary>
    private static void MigrateLegacyAi(AppSettings s)
    {
        if (s.AiEndpoint != null || s.AiModel != null || s.AiApiKey != null)
        {
            var ai = s.ActiveAi;
            if (!string.IsNullOrWhiteSpace(s.AiEndpoint)) ai.Endpoint = s.AiEndpoint;
            if (!string.IsNullOrWhiteSpace(s.AiModel)) ai.Model = s.AiModel;
            if (!string.IsNullOrWhiteSpace(s.AiApiKey)) ai.ApiKey = Unprotect(s.AiApiKey);
        }
        s.AiEndpoint = s.AiModel = s.AiApiKey = null;
    }

    public void Save(AppSettings settings)
    {
        var toDisk = settings.Clone();
        toDisk.TelegramBotToken = Protect(settings.TelegramBotToken);
        foreach (var ai in toDisk.AiProviderSettings.Values)
            ai.ApiKey = Protect(ai.ApiKey);
        File.WriteAllText(_userPath, JsonSerializer.Serialize(toDisk, Json));

        Current = settings.Clone();
        Changed?.Invoke(Current);
    }

    private const string Prefix = "dpapi:";

    private static string Protect(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(bytes);
    }

    private static string Unprotect(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix)) return value;
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value[Prefix.Length..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return ""; // encrypted by another user / machine
        }
    }
}
