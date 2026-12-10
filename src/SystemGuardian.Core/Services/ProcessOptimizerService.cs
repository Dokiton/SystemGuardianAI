using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// Every 2 seconds samples running processes, detects start/stop of profile targets,
/// lowers background priorities while a target runs, restores them afterwards and
/// records a <see cref="SessionSummary"/>.
/// </summary>
public sealed class ProcessOptimizerService : IDisposable
{
    /// <summary>
    /// Processes whose priority must never be touched. Changing these can freeze or crash Windows.
    /// Names are compared without ".exe", case-insensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> ProtectedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Required list
        "System", "Idle", "csrss", "wininit", "winlogon", "services", "lsass", "smss", "svchost", "dwm", "explorer", "SystemGuardian",
        // Other kernel-adjacent / latency-sensitive processes
        "Registry", "Memory Compression", "MemCompression", "LsaIso", "fontdrvhost", "audiodg", "ctfmon", "sihost", "conhost",
        "MsMpEng", "SecurityHealthService", "dllhost", "taskhostw", "RuntimeBroker",
        Process.GetCurrentProcess().ProcessName,
    };

    private const double HeavyCpuPercent = 5;
    private const double HeavyMemoryMb = 500;
    private const int TopHogsCount = 8;

    private readonly Database _db;
    private readonly HardwareMonitorService _hardware;
    private readonly ProcessSampler _sampler = new();
    private readonly object _sync = new();

    private List<AppProfile> _profiles = [];
    private CancellationTokenSource? _cts;
    private ActiveSession? _session;

    public ProcessOptimizerService(Database db, HardwareMonitorService hardware)
    {
        _db = db;
        _hardware = hardware;
    }

    /// <summary>Raised on a background thread with all processes from the latest sample.</summary>
    public event Action<IReadOnlyList<ProcessInfoItem>>? ProcessesSampled;
    public event Action<AppProfile>? ProfileActivated;
    public event Action<SessionSummary>? SessionEnded;
    public event Action<string>? Log;

    public AppProfile? ActiveProfile => _session?.Profile;

    public static string NormalizeName(string name)
    {
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    public static bool IsProtected(string processName) => ProtectedProcesses.Contains(NormalizeName(processName));

    public void ReloadProfiles()
    {
        var profiles = _db.GetProfiles();
        lock (_sync) _profiles = profiles;
    }

    public void Start()
    {
        if (_cts != null) return;
        ReloadProfiles();
        _hardware.MetricsUpdated += OnMetrics;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try { Tick(); }
            catch (Exception ex) { Log?.Invoke($"Ошибка оптимизатора: {ex.Message}"); }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private void Tick()
    {
        var processes = _sampler.Sample();
        ProcessesSampled?.Invoke(processes);

        var names = processes.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            if (_session == null)
            {
                var profile = _profiles.FirstOrDefault(p => names.Contains(NormalizeName(p.TargetExecutableName)));
                if (profile != null) Activate(profile, processes);
                return;
            }

            if (!names.Contains(NormalizeName(_session.Profile.TargetExecutableName)))
            {
                EndSessionLocked();
                return;
            }

            _session.AddProcessSample(processes);
            // Apply the blacklist to apps launched after the target (e.g. browser opened mid-game).
            ApplyPriorities(_session, processes, onlyBlacklist: true);
        }
    }

    private void Activate(AppProfile profile, List<ProcessInfoItem> processes)
    {
        _session = new ActiveSession(profile, DateTime.Now);
        Log?.Invoke($"Профиль «{profile.ProfileName}» активирован: обнаружен {profile.TargetExecutableName}");

        try { ProfileActivated?.Invoke(profile); } catch { }

        ApplyPriorities(_session, processes, onlyBlacklist: false);
        _session.AddProcessSample(processes);
    }

    private void ApplyPriorities(ActiveSession session, List<ProcessInfoItem> processes, bool onlyBlacklist)
    {
        var profile = session.Profile;
        var target = NormalizeName(profile.TargetExecutableName);
        var blacklist = profile.BlacklistedProcesses.Select(NormalizeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var whitelist = profile.WhitelistedProcesses.Select(NormalizeName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int changed = 0, trimmed = 0;

        foreach (var info in processes)
        {
            if (session.Changed.ContainsKey(info.Pid)) continue;
            if (IsProtected(info.Name) || whitelist.Contains(info.Name) || info.Name.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;

            bool isBlacklisted = blacklist.Contains(info.Name);
            bool isHeavy = !onlyBlacklist && profile.LowerBackgroundPriority
                           && (info.CpuPercent >= HeavyCpuPercent || info.MemoryMb >= HeavyMemoryMb);
            if (!isBlacklisted && !isHeavy) continue;

            try
            {
                using var proc = Process.GetProcessById(info.Pid);
                // Services and other session-0 processes are only touched when explicitly blacklisted.
                if (proc.SessionId == 0 && !isBlacklisted) continue;

                var original = proc.PriorityClass;
                // Never touch RealTime, and don't "raise" something already low.
                if (original is not (ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High))
                    continue;

                proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                session.Changed[info.Pid] = new ChangedProcess(info.Name, original, proc.StartTime);
                changed++;

                if (profile.ClearStandbyCache && EmptyWorkingSet(proc.Handle))
                    trimmed++;
            }
            catch
            {
                // Process exited or access denied — skip it.
            }
        }

        if (changed > 0)
            Log?.Invoke($"Понижен приоритет у {changed} процесс(ов)" + (trimmed > 0 ? $", очищен рабочий набор у {trimmed}" : ""));
    }

    private void RestorePriorities(ActiveSession session)
    {
        int restored = 0;
        foreach (var (pid, change) in session.Changed)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                // Guard against PID reuse and against the user changing the priority manually meanwhile.
                if (proc.StartTime != change.StartTime) continue;
                if (proc.PriorityClass != ProcessPriorityClass.BelowNormal) continue;
                proc.PriorityClass = change.OriginalPriority;
                restored++;
            }
            catch
            {
                // Process already exited.
            }
        }
        session.Changed.Clear();
        if (restored > 0) Log?.Invoke($"Восстановлен приоритет у {restored} процесс(ов)");
    }

    private void OnMetrics(HardwareMetrics m)
    {
        lock (_sync) _session?.AddMetrics(m);
    }

    /// <summary>Ends the current session (if any) — used on app exit so priorities are restored.</summary>
    public void StopActiveSession()
    {
        lock (_sync) EndSessionLocked();
    }

    private void EndSessionLocked()
    {
        var session = _session;
        if (session == null) return;
        _session = null;

        RestorePriorities(session);
        var summary = session.BuildSummary(DateTime.Now, TopHogsCount);
        try
        {
            _db.SaveSession(summary);
            Log?.Invoke($"Сессия {summary.AppName} завершена ({summary.Duration:hh\\:mm\\:ss}) и сохранена");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Не удалось сохранить сессию: {ex.Message}");
        }

        try { SessionEnded?.Invoke(summary); } catch { }
    }

    /// <summary>
    /// Manual "free memory": trims working sets of non-system user-session processes
    /// (never the active profile target or its whitelist). Returns how many processes were trimmed
    /// and roughly how many MB of working set were released. Blocking — call from a background thread.
    /// </summary>
    public (int processes, double freedMb) TrimBackgroundMemory()
    {
        var profile = ActiveProfile;
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (profile != null)
        {
            skip.Add(NormalizeName(profile.TargetExecutableName));
            foreach (var n in profile.WhitelistedProcesses) skip.Add(NormalizeName(n));
        }

        int count = 0;
        long freed = 0;
        var mySession = Process.GetCurrentProcess().SessionId;

        foreach (var proc in Process.GetProcesses())
        {
            using (proc)
            {
                try
                {
                    if (proc.SessionId != mySession || IsProtected(proc.ProcessName) || skip.Contains(proc.ProcessName)) continue;
                    var before = proc.WorkingSet64;
                    if (!EmptyWorkingSet(proc.Handle)) continue;
                    proc.Refresh();
                    freed += Math.Max(0, before - proc.WorkingSet64);
                    count++;
                }
                catch
                {
                    // Access denied / exited.
                }
            }
        }

        Log?.Invoke($"Ручная очистка памяти: {count} процесс(ов), освобождено ~{freed / 1024d / 1024:F0} MB рабочего набора");
        return (count, freed / 1024d / 1024);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _hardware.MetricsUpdated -= OnMetrics;
        StopActiveSession();
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    private sealed record ChangedProcess(string Name, ProcessPriorityClass OriginalPriority, DateTime StartTime);

    /// <summary>In-memory telemetry for the running session; aggregated incrementally to keep memory flat.</summary>
    private sealed class ActiveSession(AppProfile profile, DateTime start)
    {
        public AppProfile Profile { get; } = profile;
        public DateTime Start { get; } = start;
        public Dictionary<int, ChangedProcess> Changed { get; } = new();

        private double _cpuTempSum, _gpuTempSum;
        private int _cpuTempCount, _gpuTempCount;
        private double? _maxCpuTemp, _maxGpuTemp;
        private double _peakRam;

        private int _processSamples;
        private readonly Dictionary<string, (double cpuSum, double cpuMax, double memMax)> _hogs = new(StringComparer.OrdinalIgnoreCase);

        public void AddMetrics(HardwareMetrics m)
        {
            if (m.CpuTempCelsius is float c)
            {
                _cpuTempSum += c; _cpuTempCount++;
                _maxCpuTemp = Math.Max(_maxCpuTemp ?? c, c);
            }
            if (m.GpuTempCelsius is float g)
            {
                _gpuTempSum += g; _gpuTempCount++;
                _maxGpuTemp = Math.Max(_maxGpuTemp ?? g, g);
            }
            _peakRam = Math.Max(_peakRam, m.RamUsedPercent);
        }

        public void AddProcessSample(List<ProcessInfoItem> processes)
        {
            _processSamples++;
            // Sum instances with the same name (chrome, msedgewebview2...) within one sample.
            foreach (var group in processes.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                var cpu = group.Sum(p => p.CpuPercent);
                var mem = group.Sum(p => p.MemoryMb);
                _hogs.TryGetValue(group.Key, out var h);
                _hogs[group.Key] = (h.cpuSum + cpu, Math.Max(h.cpuMax, cpu), Math.Max(h.memMax, mem));
            }
        }

        public SessionSummary BuildSummary(DateTime end, int top)
        {
            var hogs = _hogs
                .Select(kv => new ResourceHog(
                    kv.Key,
                    Math.Round(kv.Value.cpuSum / Math.Max(1, _processSamples), 1),
                    Math.Round(kv.Value.cpuMax, 1),
                    Math.Round(kv.Value.memMax)))
                .OrderByDescending(h => h.AvgCpuPercent)
                .ThenByDescending(h => h.MaxMemoryMb)
                .Take(top)
                .ToList();

            return new SessionSummary
            {
                AppName = Profile.TargetExecutableName,
                StartTime = Start,
                EndTime = end,
                AvgCpuTemp = _cpuTempCount > 0 ? Math.Round(_cpuTempSum / _cpuTempCount, 1) : null,
                MaxCpuTemp = _maxCpuTemp,
                AvgGpuTemp = _gpuTempCount > 0 ? Math.Round(_gpuTempSum / _gpuTempCount, 1) : null,
                MaxGpuTemp = _maxGpuTemp,
                PeakRamPercent = Math.Round(_peakRam, 1),
                TopResourceHogsJson = JsonSerializer.Serialize(hogs),
            };
        }
    }
}
