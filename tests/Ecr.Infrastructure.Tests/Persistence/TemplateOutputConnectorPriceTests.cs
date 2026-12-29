// tests/Ecr.Infrastructure.Tests/Persistence/TemplateOutputConnectorPriceTests.cs
using System.Globalization;
using System.Text;
using Ecr.Application.Templates;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-publish-connects-columns, price: the number of SQL commands is the same for 1 and 10 columns, methodologies and documents, and a
/// version without an unconnected column costs one.
/// </summary>
[Collection("SqlServer")]
public sealed partial class TemplateOutputConnectorPriceTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task Commands_do_not_grow_with_columns_and_documents()
    {
        var small = await ArrangeAsync(columns: 1, documents: 1, methodologies: 1);
        var large = await ArrangeAsync(columns: 10, documents: 10, methodologies: 1);

        var one = await ConnectAsync(small);
        var ten = await ConnectAsync(large);

        Assert.Equal((1, 10), (one.Plan.Connected.Count, ten.Plan.Connected.Count));
        Assert.True(ten.Commands <= one.Commands, $"1: {one.Commands}, 10: {ten.Commands}\n{ten.Text}");
        Assert.InRange(one.Commands, 1, 16);
    }

    /// <summary>The months of the documents have numbers: marking them costs the same few commands for one document and for ten.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task Marking_the_calculated_months_costs_the_same_for_one_and_ten_documents()
    {
        var plain = await ConnectAsync(await ArrangeAsync(columns: 1, documents: 1, methodologies: 1));
        var small = await ArrangeAsync(columns: 1, documents: 1, methodologies: 1);
        await CalculateAsync(small);
        var large = await ArrangeAsync(columns: 1, documents: 10, methodologies: 1);
        await CalculateAsync(large);

        var one = await ConnectAsync(small);
        var ten = await ConnectAsync(large);

        Assert.Equal((1, 10), (await MarksAsync(small), await MarksAsync(large)));
        Assert.True(ten.Commands <= one.Commands, $"1: {one.Commands}, 10: {ten.Commands}\n{ten.Text}");
        Assert.InRange(one.Commands - plain.Commands, 1, 5); // Few or many documents, the months, the sheets, the entries.
    }

    /// <summary>
    /// The mark of a month whose first calculation is going on is written with the publication: it is there also when the process stops right after the commit.
    /// </summary>
    /// <remarks>Mutation: look for running calculations only after the commit - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F230")]
    public async Task A_first_calculation_that_goes_on_is_marked_in_the_transaction_of_the_publication()
    {
        var stand = await ArrangeAsync(columns: 1, documents: 1, methodologies: 1);
        await using (var db = sql.CreateContext())
        {
            db.CalculationRuns.Add(new CalculationRun(
                stand.Document.ProjectId, stand.Document.PeriodKey.Value, triggeredByUserId: null, Now.AddMinutes(-5), stand.Document.DocumentId));
            await db.SaveChangesAsync();
        }

        await ConnectAsync(stand);

        Assert.Equal(1, await MarksAsync(stand));
    }

    /// <summary>Every document of the project has the table and a current run in the month.</summary>
    private async Task CalculateAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var ids = await db.Documents.Where(d => d.ProjectId == stand.Document.ProjectId).Select(d => d.Id).ToListAsync();
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var period = stand.Document.PeriodKey;
        foreach (var id in ids)
        {
            if (id != stand.Document.DocumentId)
            {
                var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                db.TableInstances.Add(new TableInstance(period, instance, id, stand.Document.TableDefId, Now));
            }

            var run = new CalculationRun(stand.Document.ProjectId, period.Value, triggeredByUserId: null, Now.AddHours(-1), id);
            run.Complete("Succeeded", Now.AddHours(-1), profileJson: null, errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
        }

        await db.SaveChangesAsync();
    }

    private async Task<int> MarksAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        return await db.Database
            .SqlQuery<int>(
                $"""
                SELECT COUNT(*) AS Value FROM aud.RowChange AS c JOIN doc.Document AS d ON d.Id = c.DocumentId
                 WHERE d.ProjectId = {stand.Document.ProjectId} AND c.TableRowId = 0 AND c.Origin = N'CalculationSettings'
                """)
            .SingleAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task The_plan_costs_the_same_for_one_and_ten_methodologies_and_one_command_when_nothing_is_empty()
    {
        var one = await ArrangeAsync(columns: 10, documents: 1, methodologies: 1);
        var ten = await ArrangeAsync(columns: 10, documents: 1, methodologies: 10);

        var (first, firstCommands, _) = await PlanAsync(one);
        var (second, secondCommands, text) = await PlanAsync(ten);
        Assert.Equal(10, first.Connected.Count);
        Assert.Equal(10, second.Connected.Select(c => c.Fits[0].Methodology.MethodologyId).Distinct().Count());
        Assert.True(secondCommands <= firstCommands, $"1: {firstCommands}, 10: {secondCommands}\n{text}");

        await ConnectAsync(one);
        var (nothing, commands, _) = await PlanAsync(one);
        Assert.Empty(nothing.Columns);
        Assert.Equal(1, commands);
    }

    /// <summary>
    /// The script names no template and another template has a published table with the same code: a publication of the methodology is
    /// refused there, so nothing is connected. With the template in the script the column is connected.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-publish-connects-columns")]
    public async Task A_table_of_several_templates_is_connected_only_when_the_script_names_the_template()
    {
        var plain = await ArrangeAsync(columns: 1, documents: 1, methodologies: 1);
        await PublishSameTableElsewhereAsync(plain);
        var named = await ArrangeAsync(columns: 1, documents: 1, methodologies: 1, withTemplate: true);
        await PublishSameTableElsewhereAsync(named);

        Assert.Equal(UnconnectedReason.SeveralTemplates, Assert.Single((await PlanAsync(plain)).Plan.Columns).Reason);
        Assert.Null(Assert.Single((await PlanAsync(named)).Plan.Columns).Reason);
    }

    private async Task<(TemplateConnectionPlan Plan, int Commands, string Text)> PlanAsync(Stand stand)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        var plan = await Connector(db).PlanAsync(stand.Document.TemplateVersionId, CancellationToken.None);
        var seen = counter.Tally.Snapshot();
        return (plan, seen.Total, seen.Format());
    }

    /// <summary>What the publication does: plan, bindings, months of the documents.</summary>
    private async Task<(TemplateConnectionPlan Plan, int Commands, string Text)> ConnectAsync(Stand stand)
    {
        var counter = new DbCommandCounter();
        await using var db = sql.CreateContext(counter);
        counter.Tally.Reset();
        var connector = Connector(db);
        var plan = await connector.PlanAsync(stand.Document.TemplateVersionId, CancellationToken.None);
        connector.Add(plan);
        await db.SaveChangesAsync();
        await connector.QueueAsync(plan, CancellationToken.None);
        var seen = counter.Tally.Snapshot();
        return (plan, seen.Total, seen.Format());
    }

    private static TemplateOutputConnector Connector(EcrDbContext db)
        => new(
            new TemplateConnectionStore(db), new CalculationBindingStore(db), new MethodologyStore(db), MonthColumnCodes.Default,
            new TestClock(Now), dependencyGraph: null, outbox: Substitute.For<Ecr.Application.Ports.IRecalcOutbox>(),
            bindingMonths: new BindingMonthStore(db, new TestClock(Now)));

    private sealed record Stand(TestDocument Document, string TemplateCode, string TableCode);

    /// <summary>A draft with documents and result columns; the results come from the methodologies, one after another.</summary>
    private async Task<Stand> ArrangeAsync(int columns, int documents, int methodologies, bool withTemplate = false)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(202601, columnCount: 2, rowCount: 1);
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var template = await db.Templates.SingleAsync(t => t.Id == document.TemplateId);
        var table = await db.TableDefs.SingleAsync(t => t.Id == document.TableDefId);
        var value = await db.ColumnDefs.Where(c => c.Id == document.ColumnDefIds[1]).Select(c => c.Code).SingleAsync();

        for (var i = 0; i < columns; i++)
        {
            db.ColumnDefs.Add(new ColumnDef(table.Id, EcrCode.Create(Output(tag, i)), Name($"Result {i}"), 10 + i, CellDataType.Calculated));
        }

        for (var i = 1; i < documents; i++)
        {
            db.Documents.Add(new Document(document.ProjectId, $"D{tag}{i.ToString(CultureInfo.InvariantCulture)}", 1, Now));
        }

        await db.SaveChangesAsync();
        for (var m = 0; m < methodologies; m++)
        {
            var methodology = new Methodology(EcrCode.Create($"TC{m}{tag}"), Name($"Methodology {m}"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();

            var text = new StringBuilder($"rows from {(withTemplate ? template.Code + "." : string.Empty)}{table.Code};\n");
            foreach (var i in Enumerable.Range(0, columns).Where(i => i % methodologies == m))
            {
                text.Append(CultureInfo.InvariantCulture, $"output {Output(tag, i)} : t = row.{value} * {i + 2};\n");
            }

            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 9, Now, MethodologyEngine.Script);
            version.SetScript(text.ToString(), ScriptCompiler.Hash(text.ToString()));
            methodology.AddVersion(version);
            await db.SaveChangesAsync();
            // Before the calculations of the stand: a methodology published after them would mark the months by itself.
            methodology.PublishVersion(version, 1, "test", new DateOnly(2026, 1, 1), testsPassed: true, Now.AddDays(-1));
            await db.SaveChangesAsync();
        }

        return new Stand(document, template.Code, table.Code);
    }

    /// <summary>A published version of another template with a table of the same code.</summary>
    private async Task PublishSameTableElsewhereAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var template = new Template(EcrCode.Create($"TX{tag}"), Name("Other"), 1, Now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, Now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create($"S{tag}"), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        db.TableDefs.Add(new TableDef(
            sheet.Id, EcrCode.Create(stand.TableCode), Name("Table"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed));
        await db.SaveChangesAsync();
        version.Publish(1, Now);
        await db.SaveChangesAsync();
    }

    private static string Output(string tag, int index) => $"R{index.ToString(CultureInfo.InvariantCulture)}_{tag}";

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
