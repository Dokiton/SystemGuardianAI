namespace SystemGuardian.Core.Models;

/// <summary>
/// One snapshot of the machine state. Temperatures and GPU values are nullable:
/// on VMs, laptops with locked sensors or without admin rights they may be unavailable.
/// </summary>
public sealed record HardwareMetrics
{
    public float? CpuLoadPercent { get; init; }
    public float? CpuTempCelsius { get; init; }

    /// <summary>
    /// Where the CPU temperature came from: null (none), "sensor" (CPU package sensor via LibreHardwareMonitor)
    /// or "acpi" (motherboard ACPI thermal zone — approximate, used when the CPU sensor needs the missing PawnIO driver).
    /// </summary>
    public string? CpuTempSource { get; init; }

    public bool IsCpuTempApproximate => CpuTempSource == "acpi";
    public float? GpuLoadPercent { get; init; }
    public float? GpuTempCelsius { get; init; }
    public double RamUsedGb { get; init; }
    public double RamTotalGb { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public double RamUsedPercent => RamTotalGb > 0 ? RamUsedGb / RamTotalGb * 100 : 0;
}
