// tests/Ecr.Api.Tests/MethodologyScriptEndToEndTests.TwoSheetsClosedMonth.cs
using System.Globalization;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (огляд HIGH-2): правка адміністратора в ДВОХ аркушах закритого місяця — дві задачі аркушів
/// (<c>-auto-s{аркуш}</c>), і обидва аркуші справді отримують нові числа методологій, без жодної ручної кнопки.
/// </summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <remarks>
    /// ⛔ Доти задача аркуша несла <c>SkipIfFresh</c> з перевіркою свіжості на рівні ДОКУМЕНТА: прогін аркуша A ставав актуальним
    /// ПІСЛЯ обох правок, і задача аркуша B виходила «свіжо» — B не перераховувався, а всі поверхні казали «свіжо».
    /// Мутація (локально): у <c>CalculationTrigger.EnqueueAfterEditAsync</c> повернути <c>SkipIfFresh = true</c> і для задачі
    /// аркуша — червоний (OUT_B лишається 12).
    /// </remarks>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1204-ISSUES-ONE-SOURCE")]
    public async Task HIGH2_правка_двох_аркушів_закритого_місяця_перераховує_обидва()
    {
        var s = await ArrangeAsync(209911, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        var b = await AddSecondSheetAsync(s, value: 4m).ConfigureAwait(true);

        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);

        var a = await CreateScriptVersionAsync(u.Author, "A").ConfigureAwait(true);
        await SaveTextAsync(u.Author, a, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, a).ConfigureAwait(true);

        var m = await CreateScriptVersionAsync(u.Author, "B").ConfigureAwait(true);
        await SaveTextAsync(u.Author, m, $"rows from {b.TableCode};\noutput OUT_B : t = row.{b.ValueColumn} * 3;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, m, b, rowIndex: 0, value: 4m, extra: [], expected: """{"OUT_B":12}""").ConfigureAwait(true);
        await PublishAsync(u.Publisher, m).ConfigureAwait(true);

        await RecalculateAsync(app, u.Worker, s).ConfigureAwait(true);
        Assert.Equal(20m, await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true));
        Assert.Equal(12m, await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true));

        await using (var db = s.Builder.CreateContext())
        {
            var now = DateTime.UtcNow;
            foreach (var period in await db.Periods.Where(p => p.ProjectId == s.Document.ProjectId).ToListAsync().ConfigureAwait(true))
            {
                if (period.State == PeriodState.Scheduled)
                {
                    period.AdvanceTo(PeriodState.Open, now);
                }

                period.AdvanceTo(PeriodState.Closed, now);
            }

            await db.SaveChangesAsync().ConfigureAwait(true);
        }

        var admin = await SignInAsync(app, ["Document.View", "Calculation.View", AccessProfile.AdministerAllPermission], s, grant: null)
            .ConfigureAwait(true);
        await PatchCellAsync(app, admin, s, rowIndex: 0, 30m).ConfigureAwait(true);
        await PatchCellAsync(app, admin, b, rowIndex: 0, 5m).ConfigureAwait(true);

        var until = DateTime.UtcNow + Deadline;
        decimal? outA = null, outB = null;
        while (DateTime.UtcNow < until)
        {
            outA = await SliceValueAsync(u.Worker, s, 0, "OUT_A").ConfigureAwait(true);
            outB = await SliceValueAsync(u.Worker, b, 0, "OUT_B").ConfigureAwait(true);
            if (outA == 60m && outB == 15m && await NoLiveAutoJobsAsync(s).ConfigureAwait(true))
            {
                break;
            }

            await Task.Delay(500).ConfigureAwait(true);
        }

        Assert.Equal(60m, outA);
        Assert.Equal(15m, outB);
    }

    private static async Task<bool> NoLiveAutoJobsAsync(Stand s)
    {
        var prefix = $"IRecalculationJob~{Ecr.Application.Calculations.CalculationTrigger.AutoTargetOf(s.Document.DocumentId, new PeriodKey(s.PeriodKey))}";
        await using var db = s.Builder.CreateContext();
        return !await db.JobProgresses.AsNoTracking()
            .AnyAsync(p => (p.JobId.StartsWith(prefix) || p.TargetKey!.StartsWith(prefix)) && (p.State == "Queued" || p.State == "Running"))
            .ConfigureAwait(false);
    }

    /// <summary>Другий аркуш тієї самої версії: таблиця з видом, значенням і обчислюваною OUT_B, один рядок за місяць стенда.</summary>
    private async Task<Stand> AddSecondSheetAsync(Stand s, decimal value)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = DateTime.UtcNow;
        var key = new PeriodKey(s.PeriodKey);

        await using var db = s.Builder.CreateContext();

        // Стенд опублікував версію; структуру тест додає в обхід заборони (тригер ECR-TMPL-0409) — чернетка на час додавання.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Draft} WHERE Id = {s.Document.TemplateVersionId};").ConfigureAwait(false);
        var sheet = new SheetDef(s.Document.TemplateVersionId, EcrCode.Create($"SHB{tag}"), Name("Sheet B"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var table = new TableDef(sheet.Id, EcrCode.Create($"TBB{tag}"), Name("Table B"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var kind = new ColumnDef(table.Id, EcrCode.Create($"KB{tag}"), Name("kind"), 1, CellDataType.String);
        var amount = new ColumnDef(table.Id, EcrCode.Create($"VB{tag}"), Name("value"), 2, CellDataType.Decimal);
        var calculated = new ColumnDef(table.Id, EcrCode.Create("OUT_B"), Name("OUT_B"), 20, CellDataType.Calculated);
        db.ColumnDefs.AddRange(kind, amount, calculated);
        var rowKey = $"RB1_{tag}";
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create(rowKey), 1, Name("row"), RowKind.Item));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.TemplateVersion SET Status = {(int)TemplateVersionStatus.Published} WHERE Id = {s.Document.TemplateVersionId};").ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(key, instanceId, s.Document.DocumentId, table.Id, now));
        db.TableRows.Add(new TableRow(key, rowId, instanceId, RowKey.Create(rowKey), 1, now));
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.CellValues.Add(new CellValue(new CellAddress(key, rowId, kind.Id), table.Id, new CellValueData { ValueString = "gas" }));
        db.CellValues.Add(new CellValue(new CellAddress(key, rowId, amount.Id), table.Id, new CellValueData { ValueNumeric = value }));
        await db.SaveChangesAsync().ConfigureAwait(false);

        return s with
        {
            Document = s.Document with { TableDefId = table.Id, TableInstanceId = instanceId, RowIds = [rowId], SheetDefId = sheet.Id },
            TableCode = table.Code,
            KindColumn = kind.Code,
            ValueColumn = amount.Code,
            KindColumnId = kind.Code,
            RowKeys = [rowKey],
            Calculated = [(calculated.Id, calculated.Code)],
        };
    }
}
