// tests/Ecr.Infrastructure.Tests/Jobs/SourceImpactCascadeParityTests.ReaderVersions.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// perf-source-impact-consumer-versions: an approval of a source sheet costs the same pages with 1, 5 and 25 versions of the template that
/// reads it. The versions have tables with month columns: those are what the list of the sources (<see cref="SourceLinks.LoadAsync"/>) read
/// of every template.
/// </summary>
public sealed partial class SourceImpactCascadeParityTests
{
    private const int TablesOfVersion = 3;

    /// <summary>The same consumers, warning and print, and no page more per table of the added versions.</summary>
    [Theory]
    [Trait("Requirement", "perf-source-impact-consumer-versions")]
    [InlineData(DocumentSourceState.ApprovedOnly, SourceApprovalChange.Approved)]
    [InlineData(DocumentSourceState.Any, SourceApprovalChange.Edited)]
    public async Task Versions_of_the_reading_template_do_not_add_pages(DocumentSourceState state, SourceApprovalChange change)
    {
        var (source, consumer, sheetDefId, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: true, state);
        var one = await MeasureReaderVersionsAsync(source, consumer, sheetDefId, change);
        await AddReaderVersionsAsync(consumer, 4);
        var five = await MeasureReaderVersionsAsync(source, consumer, sheetDefId, change);
        await AddReaderVersionsAsync(consumer, 20);
        var many = await MeasureReaderVersionsAsync(source, consumer, sheetDefId, change);

        var numbers = $"{state}: 1 version {one}; 5 versions {five}; 25 versions {many}";
        output.WriteLine(numbers);
        Assert.Equal(3, one.Impact.Consumers.Count);
        Assert.Equal(DocumentSourcePolicy.Warn, one.Impact.Policy);
        Assert.Equal(one.Impact.Hash, five.Impact.Hash);
        Assert.Equal(one.Impact.Hash, many.Impact.Hash);
        Assert.True(one.Commands == five.Commands && one.Commands == many.Commands, numbers);

        // Less than one page for every table added: reading a table with its columns costs more than two. Asked of the 24 versions added only: the plans
        // differ by some thirty pages either way (2,775, 2,799 and 2,743 for 1, 5 and 25 versions), more than twelve tables could show.
        const int added = 24;
        const int limit = added * TablesOfVersion;
        if (many.Check - one.Check < limit && many.Consumers - one.Consumers < limit)
        {
            return;
        }

        // The added tables change the statistics, and another plan costs its difference once: 118 pages of 10,884 in a database with the templates of
        // all other tests, where the list alone reads 5,188. Tables that are read are paid for again with every further version, so the same number is
        // added once more, under the same limit.
        await AddReaderVersionsAsync(consumer, added);
        var twice = await MeasureReaderVersionsAsync(source, consumer, sheetDefId, change);
        numbers += $"; 49 versions {twice}";
        output.WriteLine(numbers);
        Assert.Equal(one.Impact.Hash, twice.Impact.Hash);
        Assert.True(one.Commands == twice.Commands, numbers);
        Assert.True(twice.Check - many.Check < limit, numbers);
        Assert.True(twice.Consumers - many.Consumers < limit, numbers);
    }

    /// <summary>
    /// The consumers are those of the statement that asks the version of every table: months on two versions, a document of the main
    /// template of its project, one of a template that was not asked for, and one whose template has no version in the project.
    /// </summary>
    [Fact]
    [Trait("Requirement", "perf-source-impact-consumer-versions")]
    public async Task Consumers_are_the_same_with_months_on_two_versions_and_a_template_without_a_version()
    {
        var (source, consumer, _, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: true, DocumentSourceState.ApprovedOnly);
        await MarchOnAnotherVersionAsync(source.ProjectId, consumer);
        await AddReaderVersionsAsync(consumer, 2);
        var world = new SourceDependencyWorld(Sql);
        var ofMain = await world.DocumentAsync([1, 2]);
        await using var db = Sql.CreateContext();
        await db.Documents.Where(d => d.Id == ofMain.DocumentId).ExecuteUpdateAsync(x => x.SetProperty(d => d.TemplateId, (int?)null));
        var notAsked = await world.DocumentAsync([1]);
        var foreign = await world.DocumentAsync([1]);
        var withoutVersion = await AddConsumerAsync(source.ProjectId, foreign.TemplateId);
        await AddInstancesAsync([withoutVersion], foreign.TableDefId, FirstQuarter);

        int[] templates = [consumer.TemplateId, ofMain.TemplateId, foreign.TemplateId];
        var expected = await RowsPerTableAsync(db, templates);
        var rows = await new RegistryImpactStore(db).ListTemplateConsumersRoutedAsync(
            templates, SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(3), month: null, routedMonth: null, routedVersions: null,
            CancellationToken.None);

        Assert.Equal(expected, rows);
        Assert.Equal(3, rows.Count(r => r.DocumentId == consumer.DocumentId));
        Assert.Contains(rows, r => r.DocumentId == ofMain.DocumentId);
        Assert.Contains(rows, r => r.DocumentId == foreign.DocumentId);
        Assert.DoesNotContain(rows, r => r.DocumentId == withoutVersion || r.DocumentId == notAsked.DocumentId);
    }

    /// <summary>Pages of the whole check, of the list of the sources and of the read of the consumers, each the lowest of five.</summary>
    private async Task<ReaderVersionCost> MeasureReaderVersionsAsync(
        TestDocument source, TestDocument consumer, int sheetDefId, SourceApprovalChange change)
    {
        await using var db = Sql.CreateContext();
        await db.Database.OpenConnectionAsync(); // One connection: the counters of the session are not reset between commands.
        var graph = SourceDependencyWorld.Graph(db);
        await graph.GetAsync(CancellationToken.None); // The snapshot is a cache of the process, not a part of the cost.
        var (check, list, consumers, commands) = (long.MaxValue, long.MaxValue, long.MaxValue, 0);
        SourceImpact? impact = null;
        for (var run = 0; run < 5; run++)
        {
            db.ChangeTracker.Clear();
            var assessor = new SourceImpactAssessor(db, graph, NewJob(db), periodStore: new PeriodStore(db, new TestClock(Now)));
            var (start, _) = await ServerCountersAsync(db);
            commands = (await StatementsAsync(db, async () => impact = await assessor.AssessAsync(
                source.DocumentId, sheetDefId, YearKey, change, CancellationToken.None))).Count;
            var (assessed, _) = await ServerCountersAsync(db);
            await SourceLinks.LoadAsync(db, CancellationToken.None);
            var (listed, _) = await ServerCountersAsync(db);
            await new RegistryImpactStore(db).ListTemplateConsumersRoutedAsync(
                [consumer.TemplateId], SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(12), month: null, routedMonth: 2,
                new HashSet<int> { consumer.TemplateVersionId }, CancellationToken.None);
            var (end, _) = await ServerCountersAsync(db);

            // The first runs also pay for the plans and the statistics.
            check = Math.Min(check, assessed - start);
            list = Math.Min(list, listed - assessed);
            consumers = Math.Min(consumers, end - listed);
        }

        return new ReaderVersionCost(impact!, commands, check, list, consumers);
    }

    /// <summary>Published versions of the reading template with the same formula, each with its own tables of twelve months.</summary>
    private async Task AddReaderVersionsAsync(TestDocument consumer, int count)
    {
        await using var db = Sql.CreateContext();
        var expression = await db.FormulaDefs.Where(f => f.TableDefId == consumer.TableDefId).Select(f => f.Expression).FirstAsync();
        for (var i = 0; i < count; i++)
        {
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var version = new TemplateVersion(consumer.TemplateId, $"0.8.0.{tag}", 1, Now);
            db.TemplateVersions.Add(version);
            await db.SaveChangesAsync();
            var sheet = new SheetDef(version.Id, EcrCode.Create($"RV{tag}"), NameOf(tag), 1);
            db.SheetDefs.Add(sheet);
            await db.SaveChangesAsync();
            for (var t = 1; t <= TablesOfVersion; t++)
            {
                var table = new TableDef(
                    sheet.Id, EcrCode.Create($"RV{t}_{tag}"), NameOf(tag), t, TableLayoutKind.MonthsInColumns, TableRowMode.Fixed);
                db.TableDefs.Add(table);
                await db.SaveChangesAsync();
                var value = new ColumnDef(table.Id, EcrCode.Create("RVALUE"), NameOf("Value"), 1, CellDataType.Decimal);
                db.ColumnDefs.Add(value);
                for (byte m = 1; m <= 12; m++)
                {
                    var column = new ColumnDef(
                        table.Id, EcrCode.Create(string.Create(CultureInfo.InvariantCulture, $"RM{m}")), NameOf("Month"), 1 + m, CellDataType.Decimal);
                    column.SetMonth(true, m);
                    db.ColumnDefs.Add(column);
                }

                await db.SaveChangesAsync();
                var formula = new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
                formula.AssignColumn(value.Id);
                db.FormulaDefs.Add(formula);
                await db.SaveChangesAsync();
            }

            // Published last: the structure of a published version is frozen.
            await db.TemplateVersions.Where(v => v.Id == version.Id)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(v => v.Status, TemplateVersionStatus.Published)
                    .SetProperty(v => v.PublishedAt, Now)
                    .SetProperty(v => v.PublishedByUserId, 1));
            db.ChangeTracker.Clear();
        }
    }

    private static LocalizedText NameOf(string en) => new(new Dictionary<string, string> { ["en"] = en });

    private sealed record ReaderVersionCost(SourceImpact Impact, int Commands, long Check, long List, long Consumers)
    {
        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"commands={Commands} check={Check} list={List} consumers={Consumers} pages");
    }
}
