// tests/Ecr.Infrastructure.Tests/Persistence/SourceLinksQueryShapeTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-links-perf-b75: "the tables of a source" is asked on hot paths (issues, submission, impact). A correlated <c>EXISTS</c> over all
/// tables once cost 3.4 million reads and 19 s on a copy of live. The list for given templates is read by seeks from the template
/// (<see cref="SourceLinks.TableIdsByTemplateAsync"/>); the rule itself stays in <see cref="SourceLinks.ReadableTableIds"/>.
/// </summary>
/// <remarks>Without <c>IsDeleted = 0</c> of the column or the table - <see cref="Прибрана_місячна_колонка_чи_таблиця_не_робить_таблицю_джерелом"/> is red.</remarks>
[Collection("SqlServer")]
public sealed class SourceLinksQueryShapeTests(SqlServerFixture sql)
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
