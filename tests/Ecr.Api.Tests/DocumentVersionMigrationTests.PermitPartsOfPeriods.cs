// tests/Ecr.Api.Tests/DocumentVersionMigrationTests.PermitPartsOfPeriods.cs
using System.Net;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F308: the parts of a divided number lie under the month of its column. A move takes them along with the period that keeps the number, whatever kind of periods
/// the project has.
/// </summary>
public sealed partial class DocumentVersionMigrationTests
{
    [Theory]
    [InlineData(PeriodKind.Monthly)]
    [InlineData(PeriodKind.Quarterly)]
    [InlineData(PeriodKind.Yearly)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task The_parts_of_a_month_column_move_with_the_number(PeriodKind kind)
    {
        var s = await ArrangeMonthOfPeriodAsync(kind, month: 5).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);

        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal([(s.TargetTableDefId, s.TargetColumns["C2"], 202605)], await PartAddressesAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// From the second quarter: the number of February stays in the first quarter on the old version, and its parts with it, though their key 202602 is also that of
    /// the second quarter; those of May move with the second quarter.
    /// </summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(5, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task A_move_from_a_quarter_leaves_the_parts_of_the_quarters_before_it(byte month, bool moves)
    {
        var s = await ArrangeMonthOfPeriodAsync(PeriodKind.Quarterly, month).ConfigureAwait(true);
        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var moved = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 202602).ConfigureAwait(true);

        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        Assert.Equal(
            [moves ? (s.TargetTableDefId, s.TargetColumns["C2"], 202600 + month) : (s.Doc.TableDefId, s.Doc.ColumnDefIds[1], 202600 + month)],
            await PartAddressesAsync(s).ConfigureAwait(true));

        // The repair of a start agrees with the move.
        var before = await PartAddressesAsync(s).ConfigureAwait(true);
        await RunSeedRepairAsync().ConfigureAwait(true);
        Assert.Equal(before, await PartAddressesAsync(s).ConfigureAwait(true));
    }

    /// <summary>
    /// F05: a year sheet keeps the number of a column without a month in January, and its parts lie under the month of their row, here March. A move from March
    /// takes the whole year of such a sheet, so the parts of March are on the version of January, where the number is.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task A_move_from_a_month_keeps_the_parts_with_the_number_of_the_year()
    {
        var s = await ArrangeAsync(Target.OnlyLabels, periodKey: 202601).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await builder.AddPeriodAsync(s.Doc, new PeriodKey(202512)).ConfigureAwait(true);
        await AddMonthsAsync(s, 202602, 202603).ConfigureAwait(true);
        await using (var db = builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id IN ({s.Doc.TemplateVersionId}, {s.TargetVersionId});
                 UPDATE cfg.TableDef SET LayoutKind = {(byte)TableLayoutKind.MonthsInColumns} WHERE Id IN ({s.Doc.TableDefId}, {s.TargetTableDefId});
                 """).ConfigureAwait(true);
        }

        await AddPartAsync(s, 202603).ConfigureAwait(true);
        using var flag = FromMonthOn();
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);

        var moved = await PostRangeAsync(client, s, dryRun: false, "FromMonth", 202603).ConfigureAwait(true);

        Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        await using var after = builder.CreateContext();
        var january = await after.TableInstances.Where(i => i.DocumentId == s.Doc.DocumentId && i.PeriodKeyValue == 202601).Select(i => i.TableDefId)
            .SingleAsync().ConfigureAwait(true);
        Assert.Equal(s.TargetTableDefId, january);
        Assert.Equal([(january, s.TargetColumns["C2"], 202603)], await PartAddressesAsync(s).ConfigureAwait(true));
    }

    /// <summary>What a move of an earlier build left on the old version, the next start brings to the version of the period that keeps the number.</summary>
    [Theory]
    [InlineData(PeriodKind.Quarterly)]
    [InlineData(PeriodKind.Yearly)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F308")]
    public async Task Parts_an_earlier_move_left_behind_are_repaired_by_the_start(PeriodKind kind)
    {
        var s = await ArrangeMonthOfPeriodAsync(kind, month: 5).ConfigureAwait(true);
        using (var app = new EcrApiFactory(sql))
        {
            using var client = await SignedInAsync(app, s.UserName).ConfigureAwait(true);
            var moved = await PostAsync(client, s, "Safe", dryRun: false).ConfigureAwait(true);
            Assert.True(moved.StatusCode == HttpStatusCode.OK, $"{moved.StatusCode}: {await moved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{app.ErrorsText}");
        }

        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.CellPermitParts.Where(p => p.DocumentId == s.Doc.DocumentId).ExecuteUpdateAsync(u => u
                .SetProperty(p => p.TableDefId, s.Doc.TableDefId).SetProperty(p => p.ColumnDefId, s.Doc.ColumnDefIds[1])).ConfigureAwait(true);
        }

        await RunSeedRepairAsync().ConfigureAwait(true);

        Assert.Equal([(s.TargetTableDefId, s.TargetColumns["C2"], 202605)], await PartAddressesAsync(s).ConfigureAwait(true));
    }

    /// <summary>C2 is the column of the month in both versions; the project has the periods of its kind up to May, and one part of the number of the month.</summary>
    private async Task<Scenario> ArrangeMonthOfPeriodAsync(PeriodKind kind, byte month)
    {
        var s = await ArrangeAsync(Target.OnlyLabels, publishTarget: false).ConfigureAwait(false);
        await SetPeriodKindAsync(s, kind).ConfigureAwait(false);
        if (kind == PeriodKind.Yearly)
        {
            // A project of one year takes no version with a copy for a month.
            await using var layouts = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await layouts.Database.ExecuteSqlAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id IN ({s.Doc.TemplateVersionId}, {s.TargetVersionId})")
                .ConfigureAwait(false);
        }

        await MakeMonthColumnAsync(s.Doc.TemplateVersionId, month: month).ConfigureAwait(false);
        await MakeMonthColumnAsync(s.TargetVersionId, publish: true, month: month).ConfigureAwait(false);
        var months = kind switch { PeriodKind.Monthly => 1, PeriodKind.Quarterly => 3, _ => 12 };
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        for (var n = 2; ((n - 1) * months) < 5; n++)
        {
            await builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(202600 + n)).ConfigureAwait(false);
        }

        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"""
             UPDATE doc.Period SET PeriodStart = DATEADD(MONTH, (PeriodKey % 100 - 1) * {months}, '2026-01-01'),
                                   PeriodEnd = DATEADD(DAY, -1, DATEADD(MONTH, PeriodKey % 100 * {months}, '2026-01-01'))
              WHERE ProjectId = {s.Doc.ProjectId}
             """).ConfigureAwait(false);
        await AddPartAsync(s, 202600 + month).ConfigureAwait(false);
        return s;
    }

    /// <summary>One part of the number of the first row in C2 of the source version, under a month.</summary>
    private async Task AddPartAsync(Scenario s, int month)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var row = await db.TableRows.Where(r => r.PeriodKeyValue == s.Doc.PeriodKey.Value && r.Id == s.Doc.RowIds[0]).Select(r => r.RowKeyValue)
            .SingleAsync().ConfigureAwait(false);
        var permit = await AnyPermitAsync(db, s.Tag).ConfigureAwait(false);
        var first = new DateOnly(month / 100, month % 100, 1);
        db.CellPermitParts.Add(new CellPermitPart(
            month, s.Doc.DocumentId, s.Doc.TableDefId, null, row, s.Doc.ColumnDefIds[1], 1, permit, first, first.AddDays(9), 3m));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<long> AnyPermitAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, string tag)
    {
        var registry = new Ecr.Domain.Entities.Configuration.RegistryDef(EcrCode.Create("PRM_PK" + tag), Name("Permit"), isTemporal: true);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var entry = new Ecr.Domain.Entities.Dictionaries.RegistryEntry(registry.Id, EcrCode.Create("P1"), Name("P1"));
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return entry.Id;
    }

    private async Task<List<(int Table, int Column, int Key)>> PartAddressesAsync(Scenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return [.. (await db.CellPermitParts.AsNoTracking().Where(p => p.DocumentId == s.Doc.DocumentId)
            .Select(p => new { p.TableDefId, p.ColumnDefId, p.PeriodKeyValue }).ToListAsync().ConfigureAwait(false))
            .Select(p => (p.TableDefId, p.ColumnDefId, p.PeriodKeyValue))];
    }
}
