// tests/Ecr.Infrastructure.Tests/Jobs/SourceImpactCascadeParityTests.VersionQuestions.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// source-impact-versions: every approval of a source sheet assesses its consumers, and the template version of a month was asked per TABLE
/// of every consumer (200 documents: 112,639 pages, 7.3 s of CPU). It is asked once per project, template and month; the answer is the same.
/// </summary>
/// <remarks>
/// A scalar function called for every row inside ONE statement does not show in a number of commands. So three more things are pinned: the
/// shape of the statements (the function never stands over the rows of <c>doc.TableInstance</c>), the executions of the function as the
/// server counts them, and the logical reads of the session. The shape is the check that always works: a server that inlines scalar
/// functions counts no executions at all.
/// </remarks>
public sealed partial class SourceImpactCascadeParityTests
{
    /// <summary>1 document with 1 table, 10 documents, 10 documents with 6 tables: the same commands and the same questions.</summary>
    [Fact]
    [Trait("Requirement", "source-impact-versions")]
    public async Task Template_versions_are_not_asked_per_document_or_table()
    {
        const int Months = 3;
        const int AddedDocuments = 9;
        const int AddedTables = 5;
        var (source, consumer, sheetDefId, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: true, DocumentSourceState.ApprovedOnly);

        var one = await MeasureVersionQuestionsAsync(source, consumer, sheetDefId);

        var documents = new List<long> { consumer.DocumentId };
        for (var i = 0; i < AddedDocuments; i++)
        {
            var added = await AddConsumerAsync(source.ProjectId, consumer.TemplateId);
            await AddInstancesAsync([added], consumer.TableDefId, FirstQuarter);
            documents.Add(added);
        }

        var ten = await MeasureVersionQuestionsAsync(source, consumer, sheetDefId);

        for (var i = 0; i < AddedTables; i++)
        {
            await AddInstancesAsync(documents, await AddTableAsync(consumer.SheetDefId, i), FirstQuarter);
        }

        var tables = await MeasureVersionQuestionsAsync(source, consumer, sheetDefId);

        var numbers = $"1 document {one}; 10 documents {ten}; 10 documents with 6 tables {tables}";
        output.WriteLine(numbers);
        Assert.Equal(Months, one.Impact.Consumers.Count);
        Assert.Equal(Months * documents.Count, ten.Impact.Consumers.Count);
        Assert.Equal(ten.Impact.Hash, tables.Impact.Hash);
        Assert.True(one.Commands == ten.Commands && one.Commands == tables.Commands, numbers);

        // One more question per month is the most that another plan may add; per table there would be hundreds.
        Assert.True(ten.FunctionCalls - one.FunctionCalls <= 2 * Months, numbers);
        Assert.True(tables.FunctionCalls - one.FunctionCalls <= 2 * Months, numbers);

        // Less than one page for every table instance added: one question about a version alone reads several.
        Assert.True(tables.StoreReads - ten.StoreReads < documents.Count * AddedTables * Months, numbers);

        foreach (var cost in new[] { one, ten, tables })
        {
            Assert.Contains(cost.AssessorStatements, AsksVersion);
            Assert.All(cost.AssessorStatements.Where(AsksVersion), AssertNotPerTable);

            // The consumers and the month that owns the change: pairs (project, template) first, the function over them.
            var store = cost.StoreStatements.Where(AsksVersion).ToList();
            Assert.Equal(2, store.Count);
            Assert.All(store, text =>
            {
                Assert.Contains("SELECT DISTINCT", text, StringComparison.Ordinal);
                Assert.DoesNotContain("[TableInstance]", text, StringComparison.Ordinal);
            });
        }
    }

    /// <summary>
    /// The answer on a mixed set: a closed approved month, an approved one, an open one, months on different template versions, a document
    /// with several tables, one with a sheet copy, one that has only a copy, one without instances (its year is archived).
    /// </summary>
    [Fact]
    [Trait("Requirement", "source-impact-versions")]
    public async Task Consumers_and_warnings_of_a_mixed_set_are_the_same()
    {
        var (source, consumer, sheetDefId, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: true, DocumentSourceState.ApprovedOnly, closeApprovedJanuary: true);
        await MarchOnAnotherVersionAsync(source.ProjectId, consumer);

        var severalTables = await AddConsumerAsync(source.ProjectId, consumer.TemplateId);
        await AddInstancesAsync([severalTables], consumer.TableDefId, FirstQuarter);
        await AddInstancesAsync([severalTables], await AddTableAsync(consumer.SheetDefId, 1), FirstQuarter);

        var withCopy = await AddConsumerAsync(source.ProjectId, consumer.TemplateId);
        var copyOfOne = await AddCopyAsync(withCopy, consumer.SheetDefId);
        await AddInstancesAsync([withCopy], consumer.TableDefId, [2]);
        await AddInstancesAsync([withCopy], consumer.TableDefId, [2], copyOfOne);
        await new SourceDependencyWorld(Sql).SetSheetAsync(consumer with { DocumentId = withCopy }, 2, DocumentStatus.Approved);

        var onlyCopy = await AddConsumerAsync(source.ProjectId, consumer.TemplateId);
        await AddInstancesAsync([onlyCopy], consumer.TableDefId, [2], await AddCopyAsync(onlyCopy, consumer.SheetDefId));
        var withoutInstances = await AddConsumerAsync(source.ProjectId, consumer.TemplateId);

        // A document without its own template lives on the main template of its project.
        var mainTemplate = await new SourceDependencyWorld(Sql).DocumentAsync([1, 2]);

        var check = await AssessAsync(source, sheetDefId, SourceApprovalChange.Approved, null, withPlan: false);

        var (january, february, march) = (SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(2), SourceDependencyWorld.Period(3));
        Assert.Equal(
            [
                (consumer.DocumentId, january, true, false, SourceImpactReasons.SkipClosed, 1),
                (consumer.DocumentId, february, true, false, SourceImpactReasons.SkipApproved, 1),
                (consumer.DocumentId, march, false, true, null, 0),
                (severalTables, january, false, false, SourceImpactReasons.SkipClosed, 1),
                (severalTables, february, false, true, null, 1),
                (severalTables, march, false, true, null, 0),
                (withCopy, february, false, true, (string?)null, 1),
            ],
            check.Consumers.Select(c => (c.DocumentId, c.PeriodKey, c.Approved, c.WillRecalculate, c.SkipReason, c.Sheets.Count)));
        Assert.All(check.Consumers, c => Assert.True(c.PolicyRelevant));
        Assert.Equal(DocumentSourcePolicy.Warn, check.Policy);
        Assert.True(check.Required);
        Assert.Equal(2, check.ApprovedCount);

        // The dialog (with the plan of the cascade) gives the print that the approval compares.
        var get = await AssessAsync(source, sheetDefId, SourceApprovalChange.Approved, null, withPlan: true);
        Assert.Equal(check.Hash, get.Hash);

        // The rows of the store, for the assessment and for the cascade, against the statement they were read with before.
        await using var db = Sql.CreateContext();
        int[] templates = [consumer.TemplateId, mainTemplate.TemplateId];
        var before = await RowsPerTableAsync(db, templates);
        var now = await new RegistryImpactStore(db).ListTemplateConsumersRoutedAsync(
            templates, january, march, month: null, routedMonth: null, routedVersions: null, CancellationToken.None);

        Assert.Equal(before, now);
        Assert.Contains(now, r => r.PeriodState == PeriodState.Closed);
        Assert.Contains(now, r => r.DocumentId == mainTemplate.DocumentId);
        Assert.DoesNotContain(now, r => r.DocumentId == onlyCopy || r.DocumentId == withoutInstances);
    }

    /// <summary>
    /// A document that gets another template while the check runs stays in the warning: the check asks the version for the template it has
    /// read. Otherwise the document would leave the answer in silence, together with its approved sheet.
    /// </summary>
    [Fact]
    [Trait("Requirement", "source-impact-versions")]
    public async Task A_document_that_changes_its_template_during_the_check_stays_in_the_answer()
    {
        var (source, consumer, sheetDefId, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: true, DocumentSourceState.ApprovedOnly);
        var before = await AssessAsync(source, sheetDefId, SourceApprovalChange.Approved, null, withPlan: false);
        Assert.Contains(before.Consumers, c => c.DocumentId == consumer.DocumentId && c.Approved);

        await using var db = Sql.CreateContext();
        await db.Database.OpenConnectionAsync();
        var connection = db.Database.GetDbConnection();
        var assessor = new SourceImpactAssessor(
            db, SourceDependencyWorld.Graph(db), NewJob(db), periodStore: new PeriodStore(db, new TestClock(Now)));
        var changed = 0;
        SourceImpact? during = null;
        using (var hook = new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   if (!ReferenceEquals(command.Connection, connection))
                   {
                       return false;
                   }

                   // The months of the tables are read after the facts of the documents and before the versions.
                   if (changed == 0 && ReadsMonthsOfTables(command.CommandText))
                   {
                       changed = SetTemplate(consumer.DocumentId, source.TemplateId);
                   }

                   return true;
               }))
        {
            during = await assessor.AssessAsync(source.DocumentId, sheetDefId, YearKey, SourceApprovalChange.Approved, CancellationToken.None);
            hook.AssertObserved();
        }

        Assert.Equal(1, changed);
        Assert.Equal(before.Consumers.Select(c => (c.DocumentId, c.PeriodKey, c.Approved)), during.Consumers.Select(c => (c.DocumentId, c.PeriodKey, c.Approved)));
        Assert.Equal(before.Hash, during.Hash);
    }

    /// <summary>
    /// The change of one month reaches only the month that owns it, per template: where the owner month is on another version, every month
    /// stays. Two templates of one project, so an owner looked up without the template gives a wrong answer.
    /// </summary>
    [Theory]
    [Trait("Requirement", "source-impact-versions")]
    [InlineData(2, new[] { 2, 3 }, new[] { 2 })]
    [InlineData(3, new[] { 1, 2, 3 }, new[] { 3 })]
    public async Task The_owner_month_is_asked_for_each_template(int changedMonth, int[] movedInMarch, int[] unmoved)
    {
        var (source, consumer, _, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: false, DocumentSourceState.ApprovedOnly);
        await MarchOnAnotherVersionAsync(source.ProjectId, consumer);
        var other = await new SourceDependencyWorld(Sql).DocumentAsync([1]);
        await using (var arrange = Sql.CreateContext())
        {
            arrange.ProjectTemplateVersions.Add(
                new ProjectTemplateVersion(source.ProjectId, other.TemplateId, SourceDependencyWorld.Period(1), other.TemplateVersionId));
            await arrange.SaveChangesAsync();

            // Only a monthly project has a month that owns the change.
            await arrange.Projects.Where(p => p.Id == source.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PeriodKind, PeriodKind.Monthly));
        }

        var ofOther = await AddConsumerAsync(source.ProjectId, other.TemplateId);
        await AddInstancesAsync([ofOther], other.TableDefId, FirstQuarter);

        await using var db = Sql.CreateContext();
        var rows = await new RegistryImpactStore(db).ListTemplateConsumersRoutedAsync(
            [consumer.TemplateId, other.TemplateId], SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(3), month: null,
            routedMonth: changedMonth, new HashSet<int> { consumer.TemplateVersionId, other.TemplateVersionId }, CancellationToken.None);

        Assert.Equal(movedInMarch.Select(SourceDependencyWorld.Period), rows.Where(r => r.DocumentId == consumer.DocumentId).Select(r => r.PeriodKey));
        Assert.Equal(unmoved.Select(SourceDependencyWorld.Period), rows.Where(r => r.DocumentId == ofOther).Select(r => r.PeriodKey));
    }

    /// <summary>
    /// Versions of many months in one question: of a template with two versions, of the main template of the project (no template named) and
    /// of a template the project does not have - that month has no version and says so, it is not missing.
    /// </summary>
    [Fact]
    [Trait("Requirement", "source-impact-versions")]
    public async Task A_month_without_a_version_is_answered_as_such()
    {
        var (source, consumer, _, _) = await ArrangeAsync(
            spreadSource: false, crossMonth: false, approveFebruary: false, DocumentSourceState.ApprovedOnly);
        await MarchOnAnotherVersionAsync(source.ProjectId, consumer);
        var foreign = await new SourceDependencyWorld(Sql).DocumentAsync([1]);
        var (january, march) = (SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(3));

        await using var db = Sql.CreateContext();
        var newer = await db.TemplateVersions.Where(v => v.TemplateId == consumer.TemplateId).MaxAsync(v => v.Id);
        var main = await db.Projects.Where(p => p.Id == source.ProjectId).Select(p => p.TemplateVersionId).SingleAsync();
        var found = await MonthTemplateVersions.FindAsync(
            db,
            [
                (source.ProjectId, consumer.TemplateId, january),
                (source.ProjectId, consumer.TemplateId, january),
                (source.ProjectId, consumer.TemplateId, march),
                (source.ProjectId, null, january),
                (source.ProjectId, foreign.TemplateId, january),
            ],
            CancellationToken.None);

        Assert.Equal(4, found.Count);
        Assert.Equal(consumer.TemplateVersionId, found[(source.ProjectId, consumer.TemplateId, january)]);
        Assert.Equal(newer, found[(source.ProjectId, consumer.TemplateId, march)]);
        Assert.Equal(main, found[(source.ProjectId, null, january)]);
        Assert.Null(found[(source.ProjectId, foreign.TemplateId, january)]);
        Assert.Empty(await MonthTemplateVersions.FindAsync(db, [], CancellationToken.None));
    }

    private static bool ReadsMonthsOfTables(string? statement)
        => statement is not null && statement.Contains("SELECT DISTINCT [t].[DocumentId], [t].[PeriodKey]", StringComparison.Ordinal)
           && !statement.Contains("JOIN", StringComparison.Ordinal);

    /// <summary>On its own connection, committed at once: another person's change.</summary>
    private int SetTemplate(long documentId, int templateId)
    {
        using var db = Sql.CreateContext();
        return db.Documents.Where(d => d.Id == documentId).ExecuteUpdate(s => s.SetProperty(d => d.TemplateId, (int?)templateId));
    }

    private static bool AsksVersion(string statement) => statement.Contains("VersionOf]", StringComparison.Ordinal);

    /// <summary>Table instances may stand only in the DISTINCT subquery below the function, never beside or above it.</summary>
    private static void AssertNotPerTable(string statement)
    {
        var instances = statement.IndexOf("[TableInstance]", StringComparison.Ordinal);
        if (instances < 0)
        {
            return;
        }

        var distinct = statement.IndexOf("SELECT DISTINCT", StringComparison.Ordinal);
        Assert.True(
            distinct >= 0 && distinct < instances && statement.LastIndexOf("VersionOf]", StringComparison.Ordinal) < distinct,
            "The version function runs for every table instance:" + Environment.NewLine + statement);
    }

    /// <summary>Cost of the check inside the approval, and of the read of the consumers alone (with the owner of the changed month).</summary>
    /// <summary>
    /// The months of a document are found by its own tables. When the server took the table instances for a few, it read those of every
    /// document of the month and dropped the foreign ones after that. A database of its own, because the statistics are set by hand.
    /// </summary>
    [Fact]
    [Trait("Requirement", "source-impact-versions")]
    public async Task Tables_of_other_documents_in_the_same_months_are_not_read()
    {
        const int foreign = 5_000;
        var own = SqlServerFixture.WithOwnDatabase("_impactmonths");
        await own.InitializeAsync();
        try
        {
            var document = await new SourceDependencyWorld(own).DocumentAsync([1, 2, 3]);
            await using var db = own.CreateContext();
            await db.Database.OpenConnectionAsync();
            var before = await ConsumerPagesAsync(db, document);

            await db.Database.ExecuteSqlAsync($"""
                ALTER TABLE doc.TableInstance NOCHECK CONSTRAINT ALL;
                WITH n AS (SELECT TOP ({foreign}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b)
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                SELECT p.PeriodKey, 10000000 + n.N, {document.DocumentId} + n.N, 1, {Now}, {Now}
                  FROM n CROSS JOIN (SELECT DISTINCT PeriodKey FROM doc.TableInstance WHERE DocumentId = {document.DocumentId}) AS p;
                UPDATE STATISTICS doc.TableInstance WITH ROWCOUNT = 1, PAGECOUNT = 1;
                UPDATE STATISTICS doc.Document WITH ROWCOUNT = 100000, PAGECOUNT = 2000;
                ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
                """);
            var after = await ConsumerPagesAsync(db, document);

            // One more level of the index is one more page per month and seek.
            Assert.True(after <= before + 20, $"{before} pages before, {after} after {foreign} tables of other documents in each month");
        }
        finally
        {
            await own.DisposeAsync();
        }
    }

    /// <summary>The lowest of a few reads: the first ones also pay for plans and statistics.</summary>
    private static async Task<long> ConsumerPagesAsync(EcrDbContext db, TestDocument document)
    {
        var lowest = long.MaxValue;
        for (var run = 0; run < 5; run++)
        {
            var (start, _) = await ServerCountersAsync(db);
            var rows = await new RegistryImpactStore(db).ListTemplateConsumersAsync(
                [document.TemplateId], SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(12), month: null, CancellationToken.None);
            var (end, _) = await ServerCountersAsync(db);
            Assert.Equal(3, rows.Count);
            Assert.All(rows, r => Assert.Equal(document.DocumentId, r.DocumentId));
            lowest = Math.Min(lowest, end - start);
        }

        return lowest;
    }

    private async Task<VersionCost> MeasureVersionQuestionsAsync(TestDocument source, TestDocument consumer, int sheetDefId)
    {
        await using var db = Sql.CreateContext();

        // One open connection: the session counters are not reset between commands.
        await db.Database.OpenConnectionAsync();
        var graph = SourceDependencyWorld.Graph(db);
        await graph.GetAsync(CancellationToken.None); // The snapshot is a cache of the process, not a part of the cost.
        VersionCost? best = null;
        for (var run = 0; run < 4; run++)
        {
            db.ChangeTracker.Clear();
            var assessor = new SourceImpactAssessor(db, graph, NewJob(db), periodStore: new PeriodStore(db, new TestClock(Now)));
            var (assessorReadsBefore, callsBefore) = await ServerCountersAsync(db);
            SourceImpact? impact = null;
            var statements = await StatementsAsync(db, async () => impact = await assessor.AssessAsync(
                source.DocumentId, sheetDefId, YearKey, SourceApprovalChange.Approved, CancellationToken.None));
            var (readsBefore, callsAfter) = await ServerCountersAsync(db);
            var store = await StatementsAsync(db, () => new RegistryImpactStore(db).ListTemplateConsumersRoutedAsync(
                [consumer.TemplateId], SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(12), month: null, routedMonth: 2,
                new HashSet<int> { consumer.TemplateVersionId }, CancellationToken.None));
            var (readsAfter, _) = await ServerCountersAsync(db);

            // The first runs also pay for compiling the plans and creating statistics.
            var cost = new VersionCost(impact!, statements, store, callsAfter - callsBefore, readsBefore - assessorReadsBefore, readsAfter - readsBefore);
            best = best is null || cost.StoreReads < best.StoreReads ? cost : best;
        }

        return best!;
    }

    private static async Task<List<string>> StatementsAsync(EcrDbContext db, Func<Task> action)
    {
        var connection = db.Database.GetDbConnection();
        var texts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using (var counter = new SqlClientCommandCounter(new CommandTally(), command =>
               {
                   if (!ReferenceEquals(command.Connection, connection))
                   {
                       return false;
                   }

                   texts.Enqueue(command.CommandText ?? string.Empty);
                   return true;
               }))
        {
            await action();
            counter.AssertObserved();
        }

        return [.. texts];
    }

    private static async Task<(long Reads, long Calls)> ServerCountersAsync(EcrDbContext db)
    {
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            SELECT (SELECT s.logical_reads FROM sys.dm_exec_sessions s WHERE s.session_id = @@SPID),
                   (SELECT ISNULL(SUM(f.execution_count), 0) FROM sys.dm_exec_function_stats f
                    WHERE f.database_id = DB_ID()
                      AND f.object_id IN (OBJECT_ID(N'doc.fn_TemplateVersionOf'), OBJECT_ID(N'doc.fn_VersionOf')));
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
    }

    /// <summary>The read of the consumers as it was: the version function for every table instance. The reference for the answer.</summary>
    private static async Task<List<RegistryImpactRow>> RowsPerTableAsync(EcrDbContext db, int[] templates)
    {
        var (first, last) = (SourceDependencyWorld.Period(1), SourceDependencyWorld.Period(3));
        var rows = await (
                from instance in db.TableInstances.AsNoTracking()
                where instance.SheetCopyId == null && instance.PeriodKeyValue >= first && instance.PeriodKeyValue <= last
                join d in db.Documents.AsNoTracking() on instance.DocumentId equals d.Id
                join period in db.Periods.AsNoTracking()
                    on new { d.ProjectId, PeriodKey = instance.PeriodKeyValue }
                    equals new { period.ProjectId, PeriodKey = period.PeriodKeyValue }
                let versionId = d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, instance.PeriodKeyValue)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, instance.PeriodKeyValue)
                where db.TemplateVersions.Any(v => templates.Contains(v.TemplateId) && v.Id == versionId)
                select new { d.Id, d.BusinessKey, d.ProjectId, PeriodKey = instance.PeriodKeyValue, period.State })
            .Distinct()
            .OrderBy(r => r.Id).ThenBy(r => r.PeriodKey)
            .ToListAsync();
        return [.. rows.Select(r => new RegistryImpactRow(r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, string.Empty))];
    }

    /// <summary>January and February stay on the version of the consumer, March is on a newer version that has no sheets.</summary>
    private async Task MarchOnAnotherVersionAsync(int projectId, TestDocument consumer)
    {
        await using var db = Sql.CreateContext();
        var newer = new TemplateVersion(consumer.TemplateId, $"0.9.0.{Guid.NewGuid():N}"[..20], 1, Now);
        db.TemplateVersions.Add(newer);
        await db.SaveChangesAsync();
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(projectId, consumer.TemplateId, SourceDependencyWorld.Period(1), consumer.TemplateVersionId),
            new ProjectTemplateVersion(projectId, consumer.TemplateId, SourceDependencyWorld.Period(3), newer.Id));
        await db.SaveChangesAsync();
    }

    private async Task<long> AddConsumerAsync(int projectId, int templateId)
    {
        await using var db = Sql.CreateContext();
        var document = new Document(projectId, $"SIV{Guid.NewGuid():N}"[..16], 1, Now, templateId);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        return document.Id;
    }

    private async Task<int> AddTableAsync(int sheetDefId, int number)
    {
        await using var db = Sql.CreateContext();
        var code = $"SIV_{number}";
        var table = new TableDef(
            sheetDefId, EcrCode.Create(code), new LocalizedText(new Dictionary<string, string> { ["en"] = code }), 100 + number,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        return table.Id;
    }

    /// <summary>The sheet and its copy in the composition of the document; returns the copy.</summary>
    private async Task<long> AddCopyAsync(long documentId, int sheetDefId)
    {
        await using var db = Sql.CreateContext();
        var original = new DocumentSheet(documentId, sheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        return copy.Id;
    }

    private async Task AddInstancesAsync(List<long> documents, int tableDefId, int[] months, long? sheetCopyId = null)
    {
        await using var db = Sql.CreateContext();
        var next = await new BulkCellLoader(Sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", documents.Count * months.Length, CancellationToken.None);
        foreach (var documentId in documents)
        {
            foreach (var month in months)
            {
                db.TableInstances.Add(new TableInstance(
                    new PeriodKey(SourceDependencyWorld.Period(month)), next++, documentId, tableDefId, Now, sheetCopyId));
            }
        }

        await db.SaveChangesAsync();
    }

    private sealed record VersionCost(
        SourceImpact Impact, List<string> AssessorStatements, List<string> StoreStatements, long FunctionCalls, long AssessorReads,
        long StoreReads)
    {
        public int Commands => AssessorStatements.Count;

        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"commands={Commands} functionCalls={FunctionCalls} assessorReads={AssessorReads} storeReads={StoreReads}");
    }
}
