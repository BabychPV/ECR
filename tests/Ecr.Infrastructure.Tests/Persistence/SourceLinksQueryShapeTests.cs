// tests/Ecr.Infrastructure.Tests/Persistence/SourceLinksQueryShapeTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-links-perf-b75: "the tables of a source" is asked on hot paths (issues, submission, impact). A correlated <c>EXISTS</c> over all
/// tables once cost 3.4 million reads and 19 s on a copy of live. The list for given templates is read by seeks from the template
/// (<see cref="SourceLinks.TableIdsByTemplateAsync"/>); the rule itself stays in <see cref="SourceLinks.ReadableTableIds"/>.
/// </summary>
/// <remarks>Without <c>IsDeleted = 0</c> of the column or the table - <see cref="Прибрана_місячна_колонка_чи_таблиця_не_робить_таблицю_джерелом"/> is red.</remarks>
[Collection("SqlServer")]
public sealed class SourceLinksQueryShapeTests(SqlServerFixture sql, ITestOutputHelper output)
{
    /// <summary>The list of source tables is read down from the template by seeks and names the tables of the shared rule.</summary>
    /// <remarks>MUTATION: <c>c.IsMonthColumn = 1</c> or <c>d.IsDeleted = 0</c> dropped from the statement - red.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task The_tables_of_a_source_equal_the_shared_rule_for_every_template()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(monthColumns: 2, ct: ct);
        await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 0, ct: ct);
        var deletedColumn = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);
        var deletedTable = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);
        var second = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 3, ct: ct);
        await using var db = sql.CreateContext();
        await db.ColumnDefs.Where(c => c.TableDefId == deletedColumn.TableDefId && c.IsMonthColumn)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);
        await db.TableDefs.Where(d => d.Id == deletedTable.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(d => d.IsDeleted, true), ct);

        var templates = await db.Templates.AsNoTracking().OrderByDescending(t => t.Id).Select(t => t.Id).Take(50).ToListAsync(ct);
        var read = await SourceLinks.TableIdsByTemplateAsync(db, templates, ct);

        var readable = SourceLinks.ReadableTableIds(db);
        var expected = await (
                from v in db.TemplateVersions
                where templates.Contains(v.TemplateId)
                join s in db.SheetDefs on v.Id equals s.TemplateVersionId
                where !s.IsDeleted
                join d in db.TableDefs on s.Id equals d.SheetDefId
                where readable.Contains(d.Id)
                select new { v.TemplateId, d.Id })
            .ToListAsync(ct);
        Assert.Equal(
            expected.Select(e => (e.TemplateId, e.Id)).Order(),
            read.SelectMany(t => t.Value.Select(id => (TemplateId: t.Key, Id: id))).Order());
        Assert.Equal([source.TableDefId, second.TableDefId], read[source.TemplateId].Order());
    }

    /// <summary>
    /// The list of the sources costs the same pages when a template that is not a source gets many tables with months: submit, approval and
    /// the panel of issues ask for it, and the month columns of every template were read each time.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "source-template-list")]
    public async Task The_list_of_sources_does_not_read_the_tables_of_other_templates()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(monthColumns: 1, ct: ct);
        var other = await builder.BuildAsync(monthColumns: 12, ct: ct);
        await using var db = sql.CreateContext();
        await db.Templates.Where(t => t.Id == source.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true), ct);
        await db.Database.OpenConnectionAsync(ct);

        var before = await PagesOfListAsync(db, source.TemplateId, ct);
        for (var i = 0; i < 60; i++)
        {
            await builder.AddTableAsync(other, TableLayoutKind.MonthsInColumns, monthColumns: 12, ct: ct);
        }

        var after = await PagesOfListAsync(db, source.TemplateId, ct);
        output.WriteLine($"pages of the list: {before} before, {after} after 60 tables of a template that is not a source");

        // Less than one page per table: a few pages move with the statistics of a filled database, reading the tables costs over two each.
        Assert.True(after < before + 60, $"pages of the list: {before} before, {after} after 60 tables of a template that is not a source");
    }

    /// <summary>The list of the sources follows the shared rule for every template: one document per project and a table that can be read.</summary>
    /// <remarks>MUTATION: <c>s.IsDeleted = 0</c>, <c>c.IsMonthColumn = 1</c> or <c>SingleDocumentPerProject = 1</c> dropped - red.</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "source-template-list")]
    public async Task The_list_of_sources_equals_the_shared_rule_for_every_template()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var single = await builder.BuildAsync(monthColumns: 2, ct: ct);
        var withoutMonths = await builder.BuildAsync(ct: ct);
        var deletedSheet = await builder.BuildAsync(monthColumns: 1, ct: ct);
        var deletedTable = await builder.BuildAsync(monthColumns: 1, ct: ct);
        var deletedColumn = await builder.BuildAsync(monthColumns: 1, ct: ct);
        var many = await builder.BuildAsync(monthColumns: 1, ct: ct);
        var monthsInRows = await builder.BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, ct: ct);
        var both = await builder.BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);
        await using var db = sql.CreateContext();
        int[] ones = [single.TemplateId, withoutMonths.TemplateId, deletedSheet.TemplateId, deletedTable.TemplateId, deletedColumn.TemplateId,
            monthsInRows.TemplateId, both.TemplateId];
        await db.Templates.Where(t => ones.Contains(t.Id)).ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true), ct);
        await db.SheetDefs.Where(s => s.Id == deletedSheet.SheetDefId).ExecuteUpdateAsync(x => x.SetProperty(s => s.IsDeleted, true), ct);
        await db.TableDefs.Where(d => d.Id == deletedTable.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(d => d.IsDeleted, true), ct);
        await db.ColumnDefs.Where(c => c.TableDefId == deletedColumn.TableDefId).ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);

        // A table that holds its months in rows: the shared rule decides whether it is a source, and the list has to follow it.
        var marked = await db.RowDefs.Where(r => r.TableDefId == monthsInRows.TableDefId || r.TableDefId == both.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.MonthNumber, (byte?)1), ct);
        Assert.True(marked >= 2, "both tables have a row with a month");

        var readable = SourceLinks.ReadableTableIds(db);
        var expected = await db.Templates
            .Where(t => db.FormulaDependencies.Any(d => d.SourceTemplateId == t.Id)
                        || (t.SingleDocumentPerProject
                            && (from v in db.TemplateVersions
                                where v.TemplateId == t.Id
                                join s in db.SheetDefs on v.Id equals s.TemplateVersionId
                                where !s.IsDeleted
                                join d in db.TableDefs on s.Id equals d.SheetDefId
                                where readable.Contains(d.Id)
                                select d.Id).Any()))
            .OrderBy(t => t.Id)
            .Select(t => t.Id)
            .ToListAsync(ct);

        var found = (await SourceLinks.LoadAsync(db, ct)).ConvertAll(l => l.SourceTemplateId);

        Assert.Equal(expected, found);
        Assert.Equal([single.TemplateId, both.TemplateId], found.Intersect([.. ones, many.TemplateId]));
        Assert.Contains(many.TemplateId, (await SourceLinks.LoadAsync(db, ct, [many.TemplateId])).ConvertAll(l => l.SourceTemplateId));
    }

    /// <summary>
    /// Pages of one read of the list, the lowest of five: a read that also makes a plan or its statistics costs more, and a high number
    /// before the change would hide a growth.
    /// </summary>
    private static async Task<long> PagesOfListAsync(EcrDbContext db, int source, CancellationToken ct)
    {
        var lowest = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var before = await SessionPagesAsync(db, ct);
            var links = await SourceLinks.LoadAsync(db, ct);
            lowest = Math.Min(lowest, await SessionPagesAsync(db, ct) - before);
            Assert.Contains(links, l => l.SourceTemplateId == source);
        }

        return lowest;
    }

    private static async Task<long> SessionPagesAsync(EcrDbContext db, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").ToListAsync(ct)).Single();

    /// <summary>
    /// The source list (expression check, editor, publish) reads the table list and the readable ids as two plain queries: only
    /// one command reads the columns, as a filter - not as a value computed for every table of every single-document template.
    /// </summary>
    /// <remarks>Mutation: <c>Readable = readable.Contains(d.Id)</c> in the projection of the table list - red (CASE).</remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "integ-source-doc-reader-generic")]
    public async Task Source_list_reads_the_month_columns_once_as_a_filter()
    {
        var ct = CancellationToken.None;
        var source = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, monthColumns: 2, ct: ct);
        var recorder = new Jobs.CommandRecorder();
        await using var db = sql.CreateContext(recorder);
        await db.Templates.Where(t => t.Id == source.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true), ct);
        await db.TemplateVersions.Where(v => v.Id == source.TemplateVersionId)
            .ExecuteUpdateAsync(x => x
                .SetProperty(v => v.Status, TemplateVersionStatus.Published)
                .SetProperty(v => v.PublishedAt, DateTime.UtcNow)
                .SetProperty(v => v.PublishedByUserId, 1), ct);

        await new SourceDocumentReader(db, NSubstitute.Substitute.For<Ecr.Application.Ports.ICalculationResultStore>())
            .ListSourceTemplatesAsync(ct);

        var text = Assert.Single(recorder.Matching("[ColumnDef]")).Text;
        Assert.DoesNotContain("CASE", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("EXISTS", text, StringComparison.OrdinalIgnoreCase);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, @"\[ColumnDef\]"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "no-hardcode-templates")]
    public async Task Прибрана_місячна_колонка_чи_таблиця_не_робить_таблицю_джерелом()
    {
        var ct = CancellationToken.None;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(layoutKind: TableLayoutKind.PerPeriodInstance, monthColumns: 2, ct: ct);
        var deletedColumn = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 1, ct: ct);
        var deletedTable = await builder.AddTableAsync(source, TableLayoutKind.PerPeriodInstance, monthColumns: 2, ct: ct);

        await using var db = sql.CreateContext();
        await db.ColumnDefs.Where(c => c.TableDefId == deletedColumn.TableDefId && c.IsMonthColumn)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.IsDeleted, true), ct);
        await db.TableDefs.Where(d => d.Id == deletedTable.TableDefId)
            .ExecuteUpdateAsync(x => x.SetProperty(d => d.IsDeleted, true), ct);

        var tables = await SourceLinks.TableIdsAsync(db, source.TemplateId, ct);

        // Кожна таблиця — один раз, навіть із кількома місячними колонками.
        Assert.Equal([source.TableDefId], tables);
    }
}
