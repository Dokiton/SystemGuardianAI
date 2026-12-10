namespace SystemGuardian.Core.Models;

public sealed record HardwareSpecs(string Cpu, string Gpu, double RamTotalGb, string Os, int LogicalCores)
{
    public override string ToString() => $"CPU: {Cpu} ({LogicalCores} потоков); GPU: {Gpu}; RAM: {RamTotalGb:F0} GB; ОС: {Os}";
}
