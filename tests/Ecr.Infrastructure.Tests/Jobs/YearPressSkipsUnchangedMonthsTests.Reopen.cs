// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.Reopen.cs
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ Огляд L #1342 (HIGH/MED), наскрізно, без підміни <c>InputsAsOfUtc</c>: другий аркуш лютого ЗАТВЕРДЖЕНО, документний прогін
/// справді переносить його числа (межа входів прогону лютого — старт прогону-джерела), а входи аркуша змінились між
/// прогоном-джерелом і цим прогоном. Доки аркуш затверджений, натискання лютий не рахує (B79). Аркуш повернули в роботу ПІСЛЯ
/// прогону (повернення лише матеріалізує) — наступне натискання рахує лютий: перенесені числа вже не захищені.
/// </summary>
/// <remarks>
/// МУТАЦІЯ: прибрати код 7 (<c>wf.ApprovalEvent.FromStatus = Approved</c>) у <c>NightlyInputChangeQuery.FirstChangeAsync</c> —
/// червоний (після повернення лише травень).
/// </remarks>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    [Fact]
    public async Task Затверджений_аркуш_повернули_після_прогону_лютий_рахується()
    {
        var (builder, document) = await ArrangeAsync();
        var secondSheet = await SecondSheetAsync(builder, document);

        // R1: документний прогін усього року рахує обидві методології.
        var first = Baseline.AddHours(1);
        Assert.Equal(Months, (await PressAsync(builder, document, screen: 202601, first, full: true)).Steps);

        // Входи лютого змінились після R1; аркуш 2 лютого затверджено.
        await CellChangeAsync(document, 202602, MonthColumn(document, 2), CellChangeOrigins.UserEdit, first.AddMinutes(20));
        await using (var db = Sql.CreateContext())
        {
            var state = new ApprovalState(document.DocumentId, secondSheet, 202602);
            state.Submit(userId: 5, first.AddMinutes(30));
            state.Approve(userId: 6, first.AddMinutes(31));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        // R2: документний прогін — лютий рахує аркуш 1, а затверджений аркуш 2 ПЕРЕНОСИТЬ із R1 (справжнє перенесення).
        var second = first.AddHours(3);
        Assert.Equal(Months, (await PressAsync(builder, document, screen: 202601, second, full: true)).Steps);
        await using (var db = Sql.CreateContext())
        {
            var february = await db.CalculationRuns.AsNoTracking()
                .Where(r => r.DocumentId == document.DocumentId && r.PeriodKey == 202602
                            && r.Status == CalculationRun.CurrentStatus)
                .SingleAsync();
            Assert.Equal(second, february.StartedAt);
            Assert.Equal(first, february.InputsAsOfUtc);
        }

        // Аркуш ще затверджений: лютий не рахується (B79), лише місяць на екрані.
        Assert.Equal([202605], (await PressAsync(builder, document, screen: 202605, second.AddHours(1))).Steps);

        // Повернення в роботу ПІСЛЯ R2 — так, як пише ReopenDocumentHandler (стан + запис журналу).
        var reopenedAt = second.AddHours(2);
        await using (var db = Sql.CreateContext())
        {
            var state = await db.ApprovalStates.SingleAsync(
                s => s.DocumentId == document.DocumentId && s.SheetDefId == secondSheet && s.PeriodKey == 202602);
            var from = state.Status;
            state.Reopen(userId: 6, "test", reopenedAt);
            db.ApprovalEvents.Add(ApprovalEvent.For(state, from, ApprovalAction.Reopen, 6, reopenedAt, "test"));
            await db.SaveChangesAsync();
        }

        // Повернення — документний вхід D-562 (будить кожен місяць із межею до нього): лютий серед них.
        var afterReopen = (await PressAsync(builder, document, screen: 202605, reopenedAt.AddHours(1))).Steps;
        Assert.Contains(202602, afterReopen);
        Assert.Contains(202605, afterReopen);
    }

    /// <summary>Другий аркуш: таблиця з екземплярами всіх місяців і власна методологія (своя версія у фейку оркестратора).</summary>
    private async Task<int> SecondSheetAsync(TestDocumentBuilder builder, TestDocument document, DateTime? createdAt = null)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = builder.CreateContext();
        var sheet = new SheetDef(document.TemplateVersionId, EcrCode.Create($"S2_{tag}"), Text("Sheet 2"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();

        var table = new TableDef(sheet.Id, EcrCode.Create($"T2_{tag}"), Text("Table 2"), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();

        var column = new ColumnDef(table.Id, EcrCode.Create($"C2_{tag}"), Text("Col"), 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();

        var loader = new BulkCellLoader(Sql.ConnectionString, 1000);
        foreach (var month in Months)
        {
            var id = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(new PeriodKey(month), id, document.DocumentId, table.Id, createdAt ?? Baseline));
        }

        var methodology = new Methodology(EcrCode.Create($"P02_{tag}"), Text("m2"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        db.CalculationBindings.Add(new CalculationBinding(table.Id, column.Id, methodology.Id, "tons", "{}"));
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Baseline);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        _versionsByMethodology = new Dictionary<int, int> { [methodology.Id] = version.Id };
        return sheet.Id;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
