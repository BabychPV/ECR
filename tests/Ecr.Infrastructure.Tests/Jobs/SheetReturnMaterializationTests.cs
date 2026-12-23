// tests/Ecr.Infrastructure.Tests/Jobs/SheetReturnMaterializationTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// D-462: повернутий (відхилений, відкликаний, перевідкритий) аркуш отримує матеріалізацію своїх екземплярів таблиць
/// з мапінгами збору на ВЕСЬ період (річний — увесь рік); аркуш без мапінгів — жодної задачі.
/// </summary>
[Collection("SqlServer")]
public sealed partial class SheetReturnMaterializationTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    public async Task Повернення_аркуша_з_мапінгом_ставить_матеріалізацію_на_весь_річний_період()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Period SET PeriodEnd = {new DateOnly(2026, 12, 31)} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {chain.PeriodKey.Value}");
        var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, Now);
        await db.SaveChangesAsync();

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == chain.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        await MapAsync(db, chain.ColumnDefIds[1], rowKey);

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await new MaterializationScheduler(db, jobs).EnqueueAfterSheetReturnAsync(
            chain.DocumentId, chain.SheetDefId, chain.PeriodKey.Value, CancellationToken.None);

        var call = Assert.Single(
            jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedAsync));
        Assert.Equal(typeof(IMaterializeCollectedDataJob), call.GetMethodInfo().GetGenericArguments()[0]);
        var task = Assert.IsType<MaterializeTask>(call.GetArguments()[1]);
        Assert.Null(task.TableDefId); // the returned sheet only, not every document of the table
        Assert.Equal(chain.TableInstanceId, task.TableInstanceId);

        // Увесь рік у поясі проєкту (+05:00), а не вікно збору.
        Assert.Equal(new DateTime(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc), task.FromUtc);
        Assert.Equal(new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc), task.ToUtc);
    }

    /// <remarks>⛔ МУТАЦІЯ: прибрати відбір за документом/аркушем — задача йде й аркушу без мапінгів.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-462")]
    public async Task Аркуш_без_мапінгів_збору_задачі_не_отримує()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        await using var db = builder.CreateContext();

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await new MaterializationScheduler(db, jobs).EnqueueAfterSheetReturnAsync(
            chain.DocumentId, chain.SheetDefId, chain.PeriodKey.Value, CancellationToken.None);

        Assert.Empty(jobs.ReceivedCalls());
    }

    /// <summary>
    /// A value held back because another month of the year was approved belongs to a month that stays as it is: returning the
    /// approved month has to ask for the whole year again, not only for the returned month, and for the row windows too.
    /// </summary>
    /// <param name="yearSheet">Whether the version keeps the sheet once a year.</param>
    /// <param name="returnedReader">Whether the returned sheet is another one, whose formula reads the shared value.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_returned_month_asks_again_for_what_the_whole_year_held_back(bool yearSheet, bool returnedReader)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        var february = await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202602));
        var march = await builder.AddPeriodInstanceAsync(chain, new PeriodKey(202603));
        await using var db = builder.CreateContext();

        foreach (var period in await db.Periods.Where(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue != 202603).ToListAsync())
        {
            period.TransitionTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        var versionId = await db.SheetDefs.Where(s => s.Id == chain.SheetDefId).Select(s => s.TemplateVersionId).SingleAsync();
        if (yearSheet)
        {
            await db.TemplateVersions.Where(v => v.Id == versionId)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        }

        var rowKey = await db.TableRows.AsNoTracking().Where(r => r.Id == chain.RowIds[0]).Select(r => r.RowKeyValue).SingleAsync();
        await MapAsync(db, chain.ColumnDefIds[1], rowKey);
        var oldWindow = await HeldBackWindowAsync(db, chain, rowKey);
        var returnedSheet = returnedReader ? await ReaderSheetAsync(db, versionId, chain) : chain.SheetDefId;

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await new MaterializationScheduler(db, jobs).EnqueueAfterSheetReturnAsync(
            chain.DocumentId, returnedSheet, 202602, CancellationToken.None);

        var requests = jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).ToList();
        var collected = requests.OfType<MaterializeTask>().Select(t => t.TableInstanceId).Order().ToList();
        var windows = requests.OfType<RowWindowFetchRequest>().Select(t => t.TableInstanceId).ToList();
        db.ChangeTracker.Clear();
        var stillCurrent = await db.RowWindowValues.Where(v => v.Id == oldWindow).Select(v => v.IsCurrent).SingleAsync();

        if (yearSheet)
        {
            // January is open and gets its values; March isn't open yet, nothing can be written there.
            Assert.Equal([chain.TableInstanceId, february.TableInstanceId], collected);
            Assert.DoesNotContain(march.TableInstanceId, collected);
            Assert.Equal([chain.TableInstanceId], windows);
            Assert.False(stillCurrent, "The window is older than the days of repeated reading: while its refusal is current, it is never read again.");
        }
        else
        {
            Assert.Equal([february.TableInstanceId], collected);
            Assert.Empty(windows);
            Assert.True(stillCurrent);
        }
    }

    /// <summary>A row window of January, refused because of an approved month, long past its days of repeated reading.</summary>
    private static async Task<long> HeldBackWindowAsync(EcrDbContext db, TestDocument chain, string rowKey)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Window" });
        var start = new ColumnDef(chain.TableDefId, EcrCode.Create($"START_{tag}"), name, 10, CellDataType.Date);
        var end = new ColumnDef(chain.TableDefId, EcrCode.Create($"END_{tag}"), name, 11, CellDataType.Date);
        db.ColumnDefs.AddRange(start, end);
        await db.SaveChangesAsync();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var target = await db.ColumnDefs.SingleAsync(c => c.Id == chain.ColumnDefIds[1]);
        var map = RowWindowMap.Create(target, start, end, null, RowWindowSummaryKind.Total, isStep: true, unitId);
        db.RowWindowMaps.Add(map);
        await db.SaveChangesAsync();

        var entityId = await db.EntityFieldMaps.Where(m => m.TargetColumnDefId == target.Id).Select(m => m.SourceEntityId).FirstAsync();
        var from = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
        var value = new RowWindowValue(
            chain.PeriodKey.Value, chain.TableInstanceId, rowKey, target.Id, map.Id, entityId, "Flare HP|Flow",
            from, from.AddHours(1), RowWindowSummaryKind.Total, unitId, from.AddHours(2));
        value.Record(
            RowWindowValueStatus.SourceError, value.ComputedBy, 5m, null, 5m, 1m, 1, 100m, ErrorCodes.AccessDenied);
        db.RowWindowValues.Add(value);
        await db.SaveChangesAsync();
        return value.Id;
    }

    /// <summary>A sheet of the same version whose formula reads the mapped column.</summary>
    private static async Task<int> ReaderSheetAsync(EcrDbContext db, int versionId, TestDocument chain)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader" });
        var sheet = new SheetDef(versionId, EcrCode.Create($"READER_{tag}"), name, 99);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create($"RT_{tag}"), name, 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var column = new ColumnDef(table.Id, EcrCode.Create($"RC_{tag}"), name, 1, CellDataType.Decimal);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table.Id, FormulaScope.Column, "0", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, 0, chain.TableDefId, rowKey: null, chain.ColumnDefIds[1], null, null, 0));
        await db.SaveChangesAsync();
        return sheet.Id;
    }

    private static async Task MapAsync(EcrDbContext db, int columnDefId, string rowKey)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var dataSource = new DataSource(
            EcrCode.Create($"Src{tag}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "D-462 sheet return" }),
            ExternalTransport.PiSqlClient, "pi-sql.example", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync();

        var entity = new SourceEntity(dataSource.Id, $"Ent{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        var map = EntityFieldMap.ToColumn(entity.Id, $"Flow_{tag}", columnDefId);
        map.SetMaterialization(rowKey, AggregationKind.Sum);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();
    }
}
