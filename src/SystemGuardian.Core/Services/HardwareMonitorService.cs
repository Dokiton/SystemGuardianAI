using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using SystemGuardian.Core.Models;

namespace SystemGuardian.Core.Services;

/// <summary>
/// Polls CPU / GPU / RAM sensors once per second and raises <see cref="MetricsUpdated"/>.
/// Any sensor that is missing (VM, unsupported board, no admin rights) is reported as null
/// instead of throwing.
/// </summary>
public sealed class HardwareMonitorService : IDisposable
{
    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
    };

    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private bool _opened;

    /// <summary>Raised on a background thread.</summary>
    public event Action<HardwareMetrics>? MetricsUpdated;

    public HardwareMetrics? Latest { get; private set; }

    private readonly Lazy<HardwareSpecs> _specs;

    public HardwareMonitorService()
    {
        _specs = new Lazy<HardwareSpecs>(ReadSpecs);
    }

    /// <summary>CPU / GPU / RAM / OS description (WMI, with LibreHardwareMonitor names as fallback). Cached.</summary>
    public HardwareSpecs Specs => _specs.Value;

    /// <summary>Short text description of detected hardware, used as context for the AI.</summary>
    public string HardwareDescription => Specs.ToString();

    public void Start()
    {
        if (_cts != null) return;

        try
        {
            _computer.Open();
            _opened = true;
        }
        catch (Exception)
        {
            // Driver could not be loaded (no admin, blocked by AV...). We still report RAM via WinAPI.
            _opened = false;
        }

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            var metrics = ReadMetrics();
            Latest = metrics;
            try { MetricsUpdated?.Invoke(metrics); }
            catch { /* a faulty subscriber must not stop monitoring */ }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    private HardwareMetrics ReadMetrics()
    {
        float? cpuLoad = null, cpuTemp = null, gpuLoad = null, gpuTemp = null;
        double ramUsed = 0, ramTotal = 0;

        lock (_sync)
        if (_opened)
        {
            foreach (var hw in _computer.Hardware)
            {
                try
                {
                    hw.Update();
                    foreach (var sub in hw.SubHardware) sub.Update();
                }
                catch { continue; }

                var sensors = hw.Sensors.Concat(hw.SubHardware.SelectMany(s => s.Sensors)).ToList();

                switch (hw.HardwareType)
                {
                    case HardwareType.Cpu:
                        cpuLoad ??= Find(sensors, SensorType.Load, "CPU Total");
                        cpuTemp ??= Find(sensors, SensorType.Temperature, "CPU Package", "Core (Tctl/Tdie)", "Core (Tctl)", "Core Average", "Core Max")
                                    ?? MaxOf(sensors, SensorType.Temperature);
                        break;

                    case HardwareType.GpuNvidia:
                    case HardwareType.GpuAmd:
                    case HardwareType.GpuIntel:
                        // Prefer a discrete GPU: take the first reading that is non-null, NVIDIA/AMD are enumerated before Intel iGPU.
                        gpuLoad ??= Find(sensors, SensorType.Load, "GPU Core", "D3D 3D");
                        gpuTemp ??= Find(sensors, SensorType.Temperature, "GPU Core", "GPU Hot Spot") ?? MaxOf(sensors, SensorType.Temperature);
                        break;

                    case HardwareType.Memory:
                        var used = Find(sensors, SensorType.Data, "Memory Used");
                        var available = Find(sensors, SensorType.Data, "Memory Available");
                        if (used is > 0 && available is not null)
                        {
                            ramUsed = used.Value;
                            ramTotal = used.Value + available.Value;
                        }
                        break;
                }
            }
        }

        if (ramTotal <= 0)
            (ramUsed, ramTotal) = ReadRamFromWinApi();

        cpuTemp = Sanitize(cpuTemp);
        string? cpuTempSource = cpuTemp != null ? "sensor" : null;
        if (cpuTemp == null && ReadAcpiThermalZone() is float acpi)
        {
            cpuTemp = acpi;
            cpuTempSource = "acpi";
        }

        return new HardwareMetrics
        {
            CpuLoadPercent = cpuLoad,
            CpuTempCelsius = cpuTemp,
            CpuTempSource = cpuTempSource,
            GpuLoadPercent = gpuLoad,
            GpuTempCelsius = Sanitize(gpuTemp),
            RamUsedGb = Math.Round(ramUsed, 2),
            RamTotalGb = Math.Round(ramTotal, 2),
            Timestamp = DateTime.Now,
        };
    }

    private HardwareSpecs ReadSpecs()
    {
        string? cpu = null, gpu = null, os = null;
        double ramGb = 0;
        try
        {
            cpu = Wmi("SELECT Name FROM Win32_Processor", "Name").FirstOrDefault();
            gpu = string.Join(" + ", Wmi("SELECT Name FROM Win32_VideoController", "Name"));
            os = Wmi("SELECT Caption FROM Win32_OperatingSystem", "Caption").FirstOrDefault();
            if (double.TryParse(Wmi("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", "TotalPhysicalMemory").FirstOrDefault(), out var bytes))
                ramGb = bytes / 1024d / 1024 / 1024;
        }
        catch
        {
            // WMI repository broken or service disabled — fall back below.
        }

        if (_opened)
        {
            lock (_sync)
            {
                cpu ??= _computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu)?.Name;
                if (string.IsNullOrWhiteSpace(gpu))
                    gpu = string.Join(" + ", _computer.Hardware
                        .Where(h => h.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                        .Select(h => h.Name));
            }
        }
        if (ramGb <= 0) ramGb = ReadRamFromWinApi().totalGb;

        return new HardwareSpecs(
            cpu?.Trim() ?? "неизвестно",
            string.IsNullOrWhiteSpace(gpu) ? "неизвестно" : gpu.Trim(),
            Math.Round(ramGb, 1),
            os ?? Environment.OSVersion.VersionString,
            Environment.ProcessorCount);
    }

    private static List<string> Wmi(string query, string property)
    {
        using var searcher = new System.Management.ManagementObjectSearcher(query);
        using var results = searcher.Get();
        return results.Cast<System.Management.ManagementBaseObject>()
            .Select(o => o[property]?.ToString())
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!)
            .ToList();
    }

    // ---------------------------------------------------------------- CPU temperature fallback

    /// <summary>
    /// LibreHardwareMonitor 0.9.5+ reads CPU temperatures through the PawnIO kernel driver, which is installed separately.
    /// Without it the CPU package sensor is missing (GPU still works through the vendor driver).
    /// </summary>
    public static bool IsPawnIoInstalled
    {
        get
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
                return key != null;
            }
            catch
            {
                return false;
            }
        }
    }

    private bool _acpiUnavailable;
    private System.Management.ManagementObjectSearcher? _acpiSearcher;

    /// <summary>
    /// Highest ACPI thermal zone temperature from the "Thermal Zone Information" performance counter.
    /// Works without admin rights and without PawnIO; on laptops it follows the CPU package closely enough for alerts.
    /// </summary>
    private float? ReadAcpiThermalZone()
    {
        if (_acpiUnavailable) return null;
        try
        {
            _acpiSearcher ??= new System.Management.ManagementObjectSearcher(
                @"root\cimv2", "SELECT HighPrecisionTemperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
            float? max = null;
            using var results = _acpiSearcher.Get();
            foreach (System.Management.ManagementBaseObject o in results)
            {
                using (o)
                {
                    if (o["HighPrecisionTemperature"] is not { } raw) continue;
                    var celsius = (float)(Convert.ToDouble(raw) / 10.0 - 273.15); // tenths of kelvin
                    if (celsius is > 0 and < 150) max = Math.Max(max ?? celsius, celsius);
                }
            }
            if (max == null) _acpiUnavailable = true; // no thermal zones on this machine: stop querying
            return max;
        }
        catch
        {
            _acpiUnavailable = true;
            return null;
        }
    }

    private static float? Find(List<ISensor> sensors, SensorType type, params string[] names)
    {
        foreach (var name in names)
        {
            var s = sensors.FirstOrDefault(x => x.SensorType == type && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (s?.Value is float v && !float.IsNaN(v)) return v;
        }
        return null;
    }

    private static float? MaxOf(List<ISensor> sensors, SensorType type)
    {
        var values = sensors.Where(s => s.SensorType == type && s.Value is > 0).Select(s => s.Value!.Value).ToList();
        return values.Count > 0 ? values.Max() : null;
    }

    /// <summary>Some boards report 0 or absurd values when a sensor is not wired.</summary>
    private static float? Sanitize(float? temp) => temp is > 0 and < 150 ? temp : null;

    private static (double usedGb, double totalGb) ReadRamFromWinApi()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status)) return (0, 0);
        const double gb = 1024d * 1024 * 1024;
        return ((status.ullTotalPhys - status.ullAvailPhys) / gb, status.ullTotalPhys / gb);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        lock (_sync)
        {
            if (!_opened) return;
            _opened = false;
            try { _computer.Close(); } catch { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
