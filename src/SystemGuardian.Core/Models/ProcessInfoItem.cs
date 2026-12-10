using System.Diagnostics;

namespace SystemGuardian.Core.Models;

public sealed record ProcessInfoItem
{
    public int Pid { get; init; }
    public string Name { get; init; } = "";
    public double CpuPercent { get; init; }
    public double MemoryMb { get; init; }

    /// <summary>Null when the process cannot be opened (protected / other session).</summary>
    public ProcessPriorityClass? Priority { get; init; }
}
