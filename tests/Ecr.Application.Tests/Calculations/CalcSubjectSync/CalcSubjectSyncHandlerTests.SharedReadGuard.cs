using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-read-architecture (огляд L, MED-1): спільне читання вʼюхи не можна видавати за свіжий стан місяця. Кеш проби і
/// кеш читання мали окремі ключі й час: свіжа проба F1 + рядки, прочитані ДО зміни в PI, → <c>Remember(F1)</c> зі старими
/// рядками → місяць «без змін» до 24 год (тихі хибні дані). Читання тепер зберігається з відбитком проби і повторно
/// використовується лише за тим самим відбитком; синк людини спільного читання не бере.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    private static object?[] GuardRow(decimal value, DateTime modified) => Row("A", Utc(2026, 3, 5, 0), modified, value);

    private static (CalcSubjectSyncHandler Handler, FakeView Source, List<CalcSubjectSyncWrite> Writes) GuardSetup(
        Func<DateTime> now, CalcSubjectSyncOptions? options = null)
    {
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = TwoBranchesOneView }, now: now, options: options);
        source.TableEnabled = true;
        source.ProbeEnabled = true;
        source.Rows = [GuardRow(2m, Utc(2026, 3, 6, 0))];
        return (handler, source, Capture(store));
    }

    private static string LastValueOf(List<CalcSubjectSyncWrite> writes, int subjectId)
        => writes.Where(w => w.SubjectId == subjectId).SelectMany(w => w.Upserts).Last(u => u.EventId == "A").ValuesJson;

    /// <summary>
    /// Рівно сценарій огляду: потік A читає березень (ще без проби) і кладе читання в спільний кеш; PI змінює березень; потік B
    /// за 4 хв — свіжа проба березня F1, спільне читання ще «живе». B має прочитати березень наново, а наступний синк B — не
    /// пропустити його як «без змін» зі старим значенням.
    /// </summary>
    /// <remarks>Мутація: перевірку відбитка в <see cref="SyncProbeMemory.TryRead"/> прибрано — B бере старі рядки, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public async Task Свіжа_проба_не_береться_зі_старим_спільним_читанням()
    {
        var now = Now;
        // Березень (кінець 01.04) стає «закритим» для проби між першим і другим синком.
        var options = new CalcSubjectSyncOptions(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        {
            ProbeSettle = Now.AddMinutes(2) - Utc(2026, 4, 1, 0),
        };
        var (handler, source, writes) = GuardSetup(() => now, options);

        await handler.SyncAsync(SubjectId, null, default);
        source.Rows = [GuardRow(3m, Utc(2026, 3, 9, 0))]; // PI змінив березень
        now = Now.AddMinutes(4);
        await handler.SyncAsync(SubjectId + 1, null, default);
        now = Now.AddMinutes(30);
        await handler.SyncAsync(SubjectId + 1, null, default);

        Assert.Contains("\"Total\":3", LastValueOf(writes, SubjectId + 1), StringComparison.Ordinal);
    }

    /// <summary>Синк людини читає джерело, а не спільне читання іншого потоку (навіть у межах 5 хв).</summary>
    /// <remarks>Мутація: синк людини бере спільне читання — старе значення, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public async Task Синк_людини_не_бере_спільного_читання()
    {
        var now = Now;
        var (handler, source, writes) = GuardSetup(() => now);

        await handler.SyncAsync(SubjectId, null, default);
        source.Rows = [GuardRow(3m, Utc(2026, 3, 9, 0))];
        now = Now.AddMinutes(1);
        await handler.SyncAsync(SubjectId + 1, 7, default);

        Assert.Contains("\"Total\":3", LastValueOf(writes, SubjectId + 1), StringComparison.Ordinal);
    }
}
