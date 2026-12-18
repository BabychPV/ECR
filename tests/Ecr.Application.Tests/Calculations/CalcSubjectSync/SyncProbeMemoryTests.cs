using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture (огляд L, MED-1): спільне читання вʼюхи зберігається з відбитком проби, знятої до нього, і
/// видається лише за тим самим відбитком; без відбитка — не зберігається і не видається.
/// </summary>
public sealed class SyncProbeMemoryTests
{
    private static readonly DateTime T = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly SyncInterval March = new(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc));
    private static readonly ExternalTable Rows = new(["ID", "Value"], [["A", 2m]], false);

    /// <remarks>Мутація: перевірку відбитка в TryRead прибрано — інший відбиток видає старі рядки, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public void Читання_видається_лише_за_тим_самим_відбитком()
    {
        var memory = new SyncProbeMemory();
        var ttl = TimeSpan.FromMinutes(5);
        memory.KeepRead(2, "V|StartTime", March, Rows, T, "P0");

        Assert.True(memory.TryRead(2, "V|StartTime", March, ["ID"], T.AddMinutes(1), ttl, "P0", out var same));
        Assert.Same(Rows, same);
        Assert.False(memory.TryRead(2, "V|StartTime", March, ["ID"], T.AddMinutes(1), ttl, "F1", out _));
        Assert.False(memory.TryRead(2, "V|StartTime", March, ["ID"], T.AddMinutes(1), ttl, null, out _));
    }
}
