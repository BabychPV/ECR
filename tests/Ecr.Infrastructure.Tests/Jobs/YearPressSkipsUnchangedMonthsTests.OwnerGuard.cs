// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.OwnerGuard.cs
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Review H1 (perf-owner-one-session): the owner cache of a press now lives over all month steps, but the document lock is
/// taken per step and a cell edit takes none. A person edits a yearly cell right after the permission to continue; the next
/// month must not compute from the cached old value. The job reads <c>doc.Document.ModifiedAt</c> before the cache is filled and at
/// the start of every step, and drops the cache on ANY difference (not "later than").
/// </summary>
/// <remarks>
/// MUTATIONS: drop <c>CheckOwnerGuardAsync</c> from <c>ExecuteStepAsync</c> - the edit tests are red (no drop); compare with "later
/// than" instead of "different" - the earlier-value test is red; drop the <c>Blind</c> rule - the fresh-touch test is red; make the
/// check drop on every step - the no-edit control is red (the press itself must not touch the document).
/// The values themselves (the old cached number against the edited one) are compared in
/// <c>CrossPeriodRoutedSqlTests.OwnerForget</c> against the real store.
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    private async Task<int> PressDroppingAsync(string touchSql, int atSessionStart)
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        await SetDocumentModifiedAsync(document.DocumentId, "DATEADD(YEAR, -20, SYSUTCDATETIME())");
        _ownerForgets = 0;
        _ownerSessionStarts = 0;
        _onOwnerSessionStart = n =>
        {
            if (n == atSessionStart && touchSql.Length > 0)
            {
                SetDocumentModifiedAsync(document.DocumentId, touchSql).GetAwaiter().GetResult();
            }
        };

        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        var steps = new List<int>();
        Assert.True(await StepAsync(builder, host, Press, steps, null));
        Assert.Equal(Months, steps);
        return _ownerForgets;
    }

    private async Task SetDocumentModifiedAsync(long documentId, string valueSql)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync($"UPDATE doc.Document SET ModifiedAt = {valueSql} WHERE Id = {documentId}");
    }

    /// <summary>A press nobody touches never drops the cache: the gain of one session over all months stays.</summary>
    [Fact]
    public async Task Натискання_без_правок_не_скидає_кеш_власників()
        => Assert.Equal(0, await PressDroppingAsync(string.Empty, 0));

    /// <summary>An edit committed after the cache was filled (a later month's step starts): the next step drops the cache.</summary>
    [Fact]
    public async Task Правка_після_заповнення_кешу_скидає_його_перед_наступним_місяцем()
        => Assert.True(await PressDroppingAsync("SYSUTCDATETIME()", 3) >= 1);

    /// <summary>An edit between the first read of the stamp and the first fill (the very start of the press) is seen too.</summary>
    [Fact]
    public async Task Правка_до_першого_заповнення_кешу_теж_скидає_його()
        => Assert.True(await PressDroppingAsync("SYSUTCDATETIME()", 1) >= 1);

    /// <summary>"Different", not "later": a stamp that went BACK (a restored value) is a change too.</summary>
    [Fact]
    public async Task Інше_значення_ModifiedAt_навіть_раніше_за_початкове_скидає_кеш()
        => Assert.True(await PressDroppingAsync("DATEADD(YEAR, -30, SYSUTCDATETIME())", 3) >= 1);

    /// <summary>
    /// TouchAsync writes only when the stored stamp is older than 5 s, so a stamp read within 6 s of its own write cannot show an
    /// edit that follows: that baseline counts as changed at the next step. (The job clock here is 2071; the stamp is "now" of the
    /// test machine, so it is set AHEAD of the job clock to be inside the window.)
    /// </summary>
    [Fact]
    public async Task Свіжа_мітка_документа_без_вікна_для_другої_правки_скидає_кеш()
    {
        var (builder, document) = await ArrangeAsync();
        _stepBudget = 600_000;
        await SetDocumentModifiedAsync(document.DocumentId, "DATEADD(YEAR, 46, SYSUTCDATETIME())");
        _ownerForgets = 0;
        _onOwnerSessionStart = null;

        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.YearScopedTargetOf(document.DocumentId, Year, null),
            PressPayload(document, 202601, full: true), CancellationToken.None, Presser);
        Assert.True(await StepAsync(builder, host, Press, [], null));

        Assert.True(_ownerForgets >= 1);
    }
}
