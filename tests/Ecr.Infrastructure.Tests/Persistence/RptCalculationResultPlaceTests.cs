using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// F169: a result in <c>rpt.v_CalculationResult</c> says where it stands: the sheet and its copy, the table, the row and the substance by
/// name, whether that sheet is approved, and whether the month is in the archive. A report no longer guesses the table from the row key.
/// </summary>
/// <remarks>
/// Both templates are made here, with codes and languages (xa, xb, xc) that exist nowhere else: a name of a template, a table or a language in
/// the text of the view would leave them empty.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait("Requirement", "F169")]
public sealed class RptCalculationResultPlaceTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int LivePeriod = 202601;

    /// <summary>Its own month, used by no other test: the archive procedures move the whole partition.</summary>
    private const int ArchivedPeriod = 205601;

    /// <summary>One key for a row of every table: only the new columns tell the results apart.</summary>
    private const string SharedKey = "SAME";

    private static readonly string[] Languages = ["xa", "xb", "xc"];

    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>First template: the original is approved, its copy is only submitted.</summary>
    private static readonly string[] FirstPlaces =
    [
        "10|Own sheet xc|First table xc|First row xc|1|2|Matter xc",
        "20|Own sheet xc|Second table xc|Second row xc|1|2|-",
        "30|Own sheet xc|First table xc|First row xc|2|1|Matter xc",
        "40|Own sheet xc|Second table xc|Second row xc|2|1|-",
        // A result written before the instance was stored: its place is not known, and no state is made up for it.
        "50|-|-|-|-|-|-",
    ];

    [Fact]
    public async Task A_result_says_its_sheet_copy_table_row_and_state()
    {
        var first = await FirstAsync(LivePeriod);
        var second = await SecondAsync(LivePeriod);

        Assert.Equal(FirstPlaces, await PlacesAsync(first.DocumentId, "xc"));
        // Never submitted, not renamed in the document, no copy: a draft under the name of its own template.
        Assert.Equal(["7|Other sheet xc|Other table xc|Other row xc|1|0|-"], await PlacesAsync(second.DocumentId, "xc"));
        Assert.Equal(["7|Other sheet xa|Other table xa|Other row xa|1|0|-"], await PlacesAsync(second.DocumentId, "xa"));
    }

    [Fact]
    public async Task Approved_only_gives_the_original_and_not_the_copy()
    {
        var first = await FirstAsync(LivePeriod);
        var second = await SecondAsync(LivePeriod);

        Assert.Equal(
            ["10", "20"],
            await TextsAsync($"""
                SELECT CAST(CAST(r.Value AS int) AS nvarchar(20)) FROM rpt.v_CalculationResult AS r
                 WHERE r.DocumentId IN ({first.DocumentId}, {second.DocumentId}) AND r.Status = 2 ORDER BY r.Value
                """));
    }

    /// <summary>I24: the numbers of a deleted copy leave with it; a report by document or by sheet would go on adding them up.</summary>
    [Fact]
    [Trait("Finding", "I24")]
    public async Task A_deleted_copy_of_a_sheet_takes_its_results_along()
    {
        var doc = await FirstAsync(LivePeriod);
        await using (var db = sql.CreateContext())
        {
            var copy = await db.DocumentSheets.AsNoTracking().Where(s => s.DocumentId == doc.DocumentId && s.CopyOfId != null).Select(s => s.Id).SingleAsync();
            await new DocumentSheetCopyStore(db).DeleteCopyAsync(doc.DocumentId, copy, CancellationToken.None);
        }

        // Those of the original stay, and so does the one that never said where it stands.
        Assert.Equal([.. FirstPlaces.Where(p => p[..2] is not ("30" or "40"))], await PlacesAsync(doc.DocumentId, "xc"));
    }

    /// <summary>
    /// A name the document gave in one language only stands in that language; in the others the sheet keeps the name of the template, and an
    /// empty name is no name.
    /// </summary>
    [Fact]
    public async Task A_sheet_renamed_in_one_language_keeps_the_template_name_in_the_others()
    {
        var doc = await FirstAsync(LivePeriod);
        await ExecuteAsync($$"""UPDATE doc.DocumentSheet SET NameOverrideL10n = N'{"xb":"Only \"b\"","xc":""}' WHERE DocumentId = {{doc.DocumentId}} AND CopyOfId IS NULL""");

        foreach (var (language, name) in new[] { ("xa", "Template sheet xa"), ("xb", "Only \"b\""), ("xc", "Template sheet xc") })
        {
            Assert.Equal([.. FirstPlaces.Select(p => p.Split('|')[1] == "-" ? "-" : name)], (await PlacesAsync(doc.DocumentId, language)).Select(p => p.Split('|')[1]));
        }
    }

    /// <summary>
    /// A template without approval never says "approved": the mode of its version tells a report to take its results as they are, as in
    /// rpt.v_DocumentCells. A result whose place is not known has no mode either.
    /// </summary>
    [Fact]
    public async Task Results_of_a_template_without_approval_are_told_by_the_mode()
    {
        var first = await FirstAsync(LivePeriod);
        var second = await SecondAsync(LivePeriod);
        await ExecuteAsync($"UPDATE cfg.TemplateVersion SET WorkflowMode = 1 WHERE Id = {second.TemplateVersionId}");

        var both = $"FROM rpt.v_CalculationResult AS r WHERE r.DocumentId IN ({first.DocumentId}, {second.DocumentId})";
        Assert.Equal(
            ["7|0|1", "10|2|0", "20|2|0", "30|1|0", "40|1|0", "50||"],
            await TextsAsync($"SELECT CONCAT(CAST(r.Value AS int), N'|', r.Status, N'|', r._WorkflowMode) {both} ORDER BY r.Value"));
        Assert.Equal(
            ["7", "10", "20"],
            await TextsAsync($"SELECT CAST(CAST(r.Value AS int) AS nvarchar(20)) {both} AND (r.Status = 2 OR r._WorkflowMode = 1) ORDER BY r.Value"));
    }

    /// <summary>The document goes over to the next version within the year: each month has the names and the mode of its own version.</summary>
    [Fact]
    public async Task Each_month_has_the_names_of_the_version_it_was_made_with()
    {
        var doc = await SecondAsync(LivePeriod);
        var next = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: LivePeriod + 1, rowCount: 1);
        await NameAsync(next, "Newer sheet", "Newer table", "Newer row");
        await ExecuteAsync($"""
            UPDATE cfg.TemplateVersion SET TemplateId = {doc.TemplateId}, Version = N'next', WorkflowMode = 1 WHERE Id = {next.TemplateVersionId};
            UPDATE doc.TableInstance SET DocumentId = {doc.DocumentId} WHERE PeriodKey = {LivePeriod + 1} AND Id = {next.TableInstanceId};
            """);
        await ResultsAsync(doc with { PeriodKey = next.PeriodKey }, (8, $"{next.TableInstanceId}", "NULL"));

        Assert.Equal(
            ["7|Other sheet xb|Other table xb|Other row xb|1|0|-", "8|Newer sheet xb|Newer table xb|Newer row xb|1|0|-"], await PlacesAsync(doc.DocumentId, "xb"));
        Assert.Equal(
            ["7|0", "8|1"],
            await TextsAsync($"SELECT CONCAT(CAST(r.Value AS int), N'|', r._WorkflowMode) FROM rpt.v_CalculationResult AS r WHERE r.DocumentId = {doc.DocumentId} ORDER BY r.Value"));
    }

    /// <summary>Green before the new columns too: it holds that none of them doubles a result or drops one.</summary>
    [Fact]
    public async Task Every_result_is_there_exactly_once()
    {
        var first = await FirstAsync(LivePeriod);
        var second = await SecondAsync(LivePeriod);

        foreach (var (document, count) in new[] { (first.DocumentId, 5), (second.DocumentId, 1) })
        {
            Assert.Equal(
                [$"{count}|{count}"],
                await TextsAsync($"SELECT CONCAT(COUNT(*), N'|', COUNT(DISTINCT ResultId)) FROM rpt.v_CalculationResult WHERE DocumentId = {document}"));
        }
    }

    [Fact]
    public async Task An_archived_month_says_the_same_and_that_it_is_archived()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, ArchivedPeriod, ArchivedPeriod);
        var doc = await FirstAsync(ArchivedPeriod);
        Assert.Equal(["0"], await ArchivedMarksAsync(doc.DocumentId));

        await ExecuteAsync($"UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId}");
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {ArchivedPeriod}, @ToPeriodKey = {ArchivedPeriod}");
        try
        {
            Assert.Equal(["0"], await TextsAsync($"SELECT CAST(COUNT(*) AS nvarchar(20)) FROM doc.TableInstance WHERE PeriodKey = {ArchivedPeriod}"));
            Assert.Equal(FirstPlaces, await PlacesAsync(doc.DocumentId, "xc"));
            Assert.Equal(["1"], await ArchivedMarksAsync(doc.DocumentId));

            // A return that was cut off leaves the tables in both places: still each result once.
            await ExecuteAsync($"""
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
                  FROM arc.TableInstance WHERE PeriodKey = {ArchivedPeriod} AND DocumentId = {doc.DocumentId}
                """);
            Assert.Equal(FirstPlaces, await PlacesAsync(doc.DocumentId, "xc"));
            Assert.Equal(["1"], await ArchivedMarksAsync(doc.DocumentId));
        }
        finally
        {
            await ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {ArchivedPeriod}, @ToPeriodKey = {ArchivedPeriod}");
        }

        Assert.Equal(FirstPlaces, await PlacesAsync(doc.DocumentId, "xc"));
        Assert.Equal(["0"], await ArchivedMarksAsync(doc.DocumentId));
    }

    /// <summary>
    /// A report that asks for the earlier columns only does not pay for the new ones, and all columns cost the same for each row at any size.
    /// </summary>
    /// <remarks>
    /// What is measured is the rows the server reads, not the pages: a name looked up by reading every row of the table grows with the square, while
    /// its pages (few, or read once and kept) and the time of a small report still look like a straight line. One document is not independent of its neighbours: with the new columns the
    /// server may read all rows of doc.DocumentSheet and pages of other documents' table instances; that part does not depend on the results asked for.
    /// <para>A sheet the document renamed costs more: its names are put together for each result, because a table of them made once would hold the sheets of
    /// all documents. With three languages that is 35 rows: 12 read from the JSON of the document and of the template, 9 of them kept by the filters, 6 joined
    /// and put in order, and 8 of the lookups of the two names and their joins.</para>
    /// </remarks>
    [Theory]
    [InlineData(false, 100)]
    [InlineData(true, 100 + 35)]
    public async Task The_price_grows_in_a_straight_line_and_the_earlier_columns_do_not_pay(bool renamed, int limit)
    {
        const string earlier = "ResultId, ProjectId, ProjectCode, DocumentId, DocumentKey, PeriodKey, MethodologyId, MethodologyCode, MethodologyVersionId, "
            + "MethodologyVersion, OutputCode, SourceRowKey, SubstanceEntryId, Value, UnitId, UnitCode, Kind, KindName, CalculationRunId, RunFinishedAt";
        const string all = earlier + ", TableInstanceId, SheetCode, SheetNameL10n, TableCode, TableNameL10n, SheetCopyOrdinal, Status, RowNameL10n, "
            + "SubstanceCode, SubstanceNameL10n, IsArchived, _WorkflowMode, PermitId, PermitEntryCode, PermitNumber, PermitSource";
        string[] added = ["TableInstance", "TableDef", "SheetDef", "DocumentSheet", "ApprovalState", "RowDef", "RegistryEntry", "TemplateVersion", "PermitSegment", "ColumnDef", "CellValue"];

        // With a handful of runs in the database a scan of them costs the server the same page as a search, and it takes the scan for each result.
        await OtherRunsAsync();
        var runsBefore = await RunsAsync();
        Assert.True(runsBefore >= OtherRuns, $"{runsBefore} runs");

        // The same of the approval states: with some twenty of them the server read them all for each result (24 rows), with many it searches them.
        var others = await OtherStatesAsync();
        try
        {
            await AssertStraightAsync(renamed, limit, earlier, all, added, runsBefore);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM wf.ApprovalState WHERE DocumentId = {others};");
        }
    }

    private async Task AssertStraightAsync(bool renamed, int limit, string earlier, string all, string[] added, long runsBefore)
    {
        Dictionary<string, long>? smaller = null;
        var size = 0;
        foreach (var rows in new[] { 6, 300, 1000 })
        {
            var doc = await FirstAsync(LivePeriod);
            await GrowAsync(doc, rows);
            if (!renamed)
            {
                await ExecuteAsync($"UPDATE doc.DocumentSheet SET NameOverrideL10n = NULL WHERE DocumentId = {doc.DocumentId}");
            }

            var (tables, _) = await CostAsync(earlier, doc.DocumentId, rows);
            Assert.Contains("CalculationResult", tables);
            Assert.Empty(tables.Intersect(added, StringComparer.Ordinal));

            var (_, steps) = await CostAsync(all, doc.DocumentId, rows);
            var read = steps.Values.Sum();
            Assert.True(read > rows, $"{rows} results: {read} rows read");

            // The runs are never read over again for each result: the two steps that may scan them pass them once at most.
            // Counted here: each document of this test has added a run of its own.
            var scanned = RunScans(steps);
            var runs = await RunsAsync();
            Assert.True(
                scanned <= 2 * runs,
                $"{rows} results: {scanned} rows read by scans of {runs} runs ({runsBefore} before the documents of this test). {Most(steps)}");
            if (smaller is not null)
            {
                // A row key wrapped in a function inside the join is not caught here: the server answers it with a hash or merge join.
                var less = smaller.Values.Sum();
                // One pass over the runs, which the server takes for many results and not for few, is no price of a result: it is bounded above.
                var addedRows = read - scanned - (less - RunScans(smaller));
                output.WriteLine($"{size} -> {rows} results, renamed {renamed}: {addedRows / (rows - size)} rows read for each added result; the limit is {limit}");
                Assert.True(
                    addedRows <= (long)limit * (rows - size),
                    $"{size} results: {less} rows read, {rows} results: {read}. {Grown(smaller, steps, rows - size)}{Environment.NewLine}Read most for {size}: {Most(smaller)}");
            }

            (smaller, size) = (steps, rows);
        }
    }

    /// <summary>
    /// The templates and documents of others do not make a result dearer: its permit column and the copy of its sheet are looked for by their keys. Read
    /// whole for each result, 500 columns and 500 sheets of others cost 300 results 150,000 rows each.
    /// </summary>
    [Fact]
    public async Task The_price_does_not_grow_with_the_templates_and_documents_of_others()
    {
        const int results = 300;
        const int others = 500;
        const string all = "ResultId, SheetNameL10n, TableNameL10n, SheetCopyOrdinal, RowNameL10n, SubstanceNameL10n, PermitId, PermitEntryCode, PermitNumber, PermitSource";
        var doc = await FirstAsync(LivePeriod);
        await GrowAsync(doc, results);
        var (_, before) = await CostAsync(all, doc.DocumentId, results);

        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: LivePeriod, rowCount: 1);
        var code = $"F169{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        try
        {
            await ExecuteAsync($$"""
                SELECT TOP ({{others}}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
                INSERT INTO cfg.RegistryDef (Code, NameL10n) VALUES (N'{{code}}', N'{"xa":"Others"}');
                DECLARE @registry int = SCOPE_IDENTITY();
                INSERT INTO cfg.PermitGroup (Code, NameL10n, DescriptionL10n, RegistryDefId, CreatedAt, CreatedByUserId, UpdatedAt, UpdatedByUserId)
                VALUES (N'{{code}}', N'{"xa":"Others"}', N'{"xa":"Others"}', @registry, SYSUTCDATETIME(), 1, SYSUTCDATETIME(), 1);
                INSERT INTO cfg.ColumnDef (TableDefId, Code, HeaderL10n, Ordinal, DataType, LookupRegistryDefId)
                SELECT {{other.TableDefId}}, CONCAT(N'{{code}}_', n.No), N'{"xa":"Permit"}', 1000 + n.No, 5, @registry FROM #n AS n;
                INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, NameOverrideL10n) VALUES ({{other.DocumentId}}, {{other.SheetDefId}}, N'{"xa":"Others"}');
                DECLARE @sheet bigint = SCOPE_IDENTITY();
                INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, CopyOfId, CopyOrdinal)
                SELECT {{other.DocumentId}}, {{other.SheetDefId}}, @sheet, n.No + 1 FROM #n AS n;
                """);
            var (_, after) = await CostAsync(all, doc.DocumentId, results);
            var (less, more) = (before.Values.Sum(), after.Values.Sum());
            // Once for the whole report they may be read, by several steps.
            Assert.True(more - less <= 20L * others, $"{less} rows read, beside {others} columns and sheets of others {more}. {Grown(before, after, results)}");
        }
        finally
        {
            // The other tests of the class count what is read of these tables.
            await ExecuteAsync($"""
                DELETE FROM cfg.ColumnDef WHERE TableDefId = {other.TableDefId} AND Code LIKE N'{code}[_]%';
                DELETE FROM cfg.PermitGroup WHERE Code = N'{code}';
                DELETE FROM cfg.RegistryDef WHERE Code = N'{code}';
                DELETE FROM doc.DocumentSheet WHERE DocumentId = {other.DocumentId} AND CopyOfId IS NOT NULL;
                DELETE FROM doc.DocumentSheet WHERE DocumentId = {other.DocumentId};
                """);
        }
    }

    /// <summary>
    /// A report of one document does not pay for the sheets other documents have renamed, whichever way the document is asked for. The pages of the session
    /// are counted: what a function reads to fill a table of its own is in them, and in no plan.
    /// </summary>
    [Fact]
    public async Task The_price_does_not_grow_with_the_sheets_other_documents_renamed()
    {
        const int results = 20;
        const int others = 5_000;

        // Read once by any way, they cost more; a level more in an index costs a page for each search, a few for each of the results.
        const int limit = others / 10;
        const string columns = "ResultId, Value, SheetCode, SheetNameL10n, TableNameL10n, SheetCopyOrdinal, RowNameL10n, SubstanceNameL10n, PermitNumber";
        var doc = await FirstAsync(LivePeriod);
        await GrowAsync(doc, results);
        var key = Assert.Single(await TextsAsync($"SELECT BusinessKey FROM doc.Document WHERE Id = {doc.DocumentId}"));
        string[] reports =
        [
            $"SELECT COUNT(*), SUM(CAST(CHECKSUM({columns}) AS bigint)) FROM rpt.v_CalculationResult WHERE DocumentId = {doc.DocumentId}",
            $"SELECT COUNT(*), SUM(CAST(CHECKSUM({columns}) AS bigint)) FROM rpt.v_CalculationResult WHERE DocumentKey = N'{key}'",
        ];
        var before = new List<long>();
        foreach (var report in reports)
        {
            before.Add(await SessionPagesAsync(report, results));
        }

        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: LivePeriod, rowCount: 1);
        var code = $"F169{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        try
        {
            await ExecuteAsync($$"""
                INSERT INTO cfg.SheetDef (TemplateVersionId, Code, NameL10n, Ordinal)
                SELECT TOP ({{others}}) {{other.TemplateVersionId}}, CONCAT(N'{{code}}_', n.No), N'{"xa":"Others a","xb":"Others b","xc":"Others c"}', 1000 + n.No
                  FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 ORDER BY n.No;
                INSERT INTO doc.DocumentSheet (DocumentId, SheetDefId, NameOverrideL10n)
                SELECT {{other.DocumentId}}, s.Id, N'{"xa":"Renamed a","xb":"Renamed b","xc":"Renamed c"}'
                  FROM cfg.SheetDef AS s WHERE s.TemplateVersionId = {{other.TemplateVersionId}} AND s.Code LIKE N'{{code}}[_]%';
                """);
            Assert.Equal(
                [$"{others}"],
                await TextsAsync($"SELECT CAST(COUNT(*) AS nvarchar(20)) FROM doc.DocumentSheet WHERE DocumentId = {other.DocumentId} AND CopyOfId IS NULL AND NameOverrideL10n IS NOT NULL"));

            foreach (var (report, less) in reports.Zip(before))
            {
                var more = await SessionPagesAsync(report, results);
                Assert.True(more - less <= limit, $"{less} pages, beside {others} renamed sheets of others {more}; the limit is {limit} more. {report}");
            }
        }
        finally
        {
            // The other tests of the class count what is read of these tables.
            await ExecuteAsync($"""
                DELETE FROM doc.DocumentSheet WHERE DocumentId = {other.DocumentId};
                DELETE FROM cfg.SheetDef WHERE TemplateVersionId = {other.TemplateVersionId} AND Code LIKE N'{code}[_]%';
                """);
        }
    }

    /// <summary>
    /// A report of one document without a month reads its own results, not those of others: calc.CalculationResult is the biggest table the views read, and
    /// with the month first in the key of the index a document alone could not be looked for.
    /// </summary>
    [Fact]
    public async Task A_report_of_a_document_without_a_month_does_not_read_the_results_of_others()
    {
        const int results = 300;
        const int others = 20_000;
        var doc = await FirstAsync(LivePeriod);
        await GrowAsync(doc, results);
        var other = await SecondAsync(LivePeriod);
        var code = $"F169{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        string[] reports = ["ResultId, Value, OutputCode, RunFinishedAt", "ResultId, Value, SheetNameL10n, RowNameL10n, PermitNumber"];
        var before = new List<Dictionary<string, long>>();
        foreach (var columns in reports)
        {
            before.Add(await ReadOfResultsAsync(columns));
        }

        try
        {
            await ExecuteAsync($"""
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, SubstanceEntryId, OutputCode, Value, UnitId, TableInstanceId)
                SELECT NEXT VALUE FOR calc.CalculationResultSeq, s.CalculationRunId, s.MethodologyVersionId, s.PeriodKey, s.DocumentId, CONCAT(N'{code}_', n.No),
                       s.SubstanceEntryId, s.OutputCode, n.No, s.UnitId, s.TableInstanceId
                  FROM (SELECT TOP (1) * FROM calc.CalculationResult WHERE PeriodKey = {LivePeriod} AND DocumentId = {other.DocumentId}) AS s
                 CROSS JOIN (SELECT TOP ({others}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
                UPDATE STATISTICS calc.CalculationResult;
                """);

            foreach (var (columns, less) in reports.Zip(before))
            {
                var more = await ReadOfResultsAsync(columns);
                Assert.True(
                    more.Values.Sum() - less.Values.Sum() <= others / 10,
                    $"{columns}: {results} results shown, rows read {Most(less)}; beside {others} results of others {Most(more)}");
            }
        }
        finally
        {
            // The other tests of the class count what is read of this table.
            await ExecuteAsync($"""
                DELETE FROM calc.CalculationResult WHERE PeriodKey = {LivePeriod} AND DocumentId = {other.DocumentId} AND SourceRowKey LIKE N'{code}[_]%';
                UPDATE STATISTICS calc.CalculationResult;
                """);
        }

        async Task<Dictionary<string, long>> ReadOfResultsAsync(string columns)
        {
            var (_, steps) = await CostAsync(columns, doc.DocumentId, results);
            var read = steps.Where(s => s.Key.Contains(" [CalculationResult] ", StringComparison.Ordinal)).ToDictionary();
            Assert.NotEmpty(read);
            return read;
        }
    }

    private static LocalizedText Named(string name)
        => new(Languages.ToDictionary(language => language, language => $"{name} {language}"));

    /// <summary>One sheet with two tables that share a row key, renamed in the document, and a copy of that sheet.</summary>
    private async Task<TestDocument> FirstAsync(int period)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var one = await builder.BuildAsync(periodKey: period, rowCount: 1);
        var two = await builder.AddTableAsync(one, TableLayoutKind.PerPeriodInstance, monthColumns: 0, rowCount: 1);
        await NameAsync(one, "Template sheet", "First table", "First row");
        await NameAsync(two, "Template sheet", "Second table", "Second row");

        long copyId, substance;
        await using (var db = sql.CreateContext())
        {
            var original = new DocumentSheet(one.DocumentId, one.SheetDefId);
            original.Rename(Named("Own sheet"));
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);

            var registry = new RegistryDef(EcrCode.Create($"F169{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Named("Matters"), isTemporal: false);
            db.RegistryDefs.Add(registry);
            await db.SaveChangesAsync();
            copyId = copy.Id;
            var entry = new RegistryEntry(registry.Id, EcrCode.Create("MATTER"), Named("Matter"), createdByUserId: 1, Now);
            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync();
            substance = Convert.ToInt64(entry.Id, CultureInfo.InvariantCulture);
        }

        await ExecuteAsync($"""
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT ti.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, ti.DocumentId, ti.TableDefId, ti.CreatedAt, ti.ModifiedAt, {copyId}
              FROM doc.TableInstance AS ti WHERE ti.PeriodKey = {period} AND ti.DocumentId = {one.DocumentId};
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId, Status, ApprovedAt)
            VALUES ({one.DocumentId}, {one.SheetDefId}, {period}, NULL, 2, '2026-01-20'),
                   ({one.DocumentId}, {one.SheetDefId}, {period}, {copyId}, 1, NULL);
            """);

        string Instance(TestDocument table, string copy) =>
            $"(SELECT Id FROM doc.TableInstance WHERE PeriodKey = {period} AND DocumentId = {table.DocumentId} AND TableDefId = {table.TableDefId} AND SheetCopyId {copy})";
        await ResultsAsync(
            one,
            (10, Instance(one, "IS NULL"), $"{substance}"),
            (20, Instance(two, "IS NULL"), "NULL"),
            (30, Instance(one, $"= {copyId}"), $"{substance}"),
            (40, Instance(two, $"= {copyId}"), "NULL"),
            (50, "NULL", "NULL"));
        return one;
    }

    /// <summary>Another template: one table, the same row key, nothing submitted and no row about the sheet in the document.</summary>
    private async Task<TestDocument> SecondAsync(int period)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: period, rowCount: 1);
        await NameAsync(doc, "Other sheet", "Other table", "Other row");
        await ResultsAsync(doc, (7, $"{doc.TableInstanceId}", "NULL"));
        return doc;
    }

    private async Task NameAsync(TestDocument doc, string sheetName, string tableName, string rowName)
    {
        await using var db = sql.CreateContext();
        (await db.SheetDefs.SingleAsync(s => s.Id == doc.SheetDefId)).Rename(Named(sheetName));
        (await db.TableDefs.SingleAsync(t => t.Id == doc.TableDefId)).Rename(Named(tableName));
        db.RowDefs.Add(new RowDef(doc.TableDefId, RowKey.Create(SharedKey), 100, Named(rowName), RowKind.Item));
        await db.SaveChangesAsync();
    }

    /// <summary>A current run of the document with a result for each value, all under the same row key.</summary>
    private async Task ResultsAsync(TestDocument doc, params (int Value, string Instance, string Substance)[] results)
    {
        long runId;
        int versionId, unitId;
        await using (var db = sql.CreateContext())
        {
            var methodology = new Methodology(EcrCode.Create($"F169{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Named("Method"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
            db.MethodologyVersions.Add(version);
            var run = new CalculationRun(doc.ProjectId, doc.PeriodKey.Value, triggeredByUserId: null, Now, doc.DocumentId);
            run.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            (runId, versionId) = (run.Id, version.Id);
            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        }

        foreach (var (value, instance, substance) in results)
        {
            await ExecuteAsync($"""
                DECLARE @instance bigint = {instance};
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, SubstanceEntryId, OutputCode, Value, UnitId, TableInstanceId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {runId}, {versionId}, {doc.PeriodKey.Value}, {doc.DocumentId}, N'{SharedKey}',
                        {substance}, N'OUT', {value}, {unitId}, @instance);
                """);
        }
    }

    /// <summary>Exactly <paramref name="rows"/> results with an instance: each table of the sheet and of its copy gets rows of its own.</summary>
    private Task GrowAsync(TestDocument doc, int rows)
        => ExecuteAsync($"""
            SELECT TOP ({(rows + 3) / 4}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No INTO #n FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;
            INSERT INTO cfg.RowDef (TableDefId, RowKey, Ordinal, LabelL10n, RowKind)
            SELECT td.Id, CONCAT(N'N', n.No), 1000 + n.No, (SELECT CONCAT(N'Row ', n.No) AS xb FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), {(int)RowKind.Item}
              FROM cfg.TableDef AS td CROSS JOIN #n AS n WHERE td.SheetDefId = {doc.SheetDefId};
            SELECT TOP (1) * INTO #sample FROM calc.CalculationResult
             WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId} AND SubstanceEntryId IS NOT NULL;
            DELETE FROM calc.CalculationResult WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId};
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, SubstanceEntryId, OutputCode, Value, UnitId, TableInstanceId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, s.CalculationRunId, s.MethodologyVersionId, s.PeriodKey, s.DocumentId, CONCAT(N'N', p.No),
                   s.SubstanceEntryId, s.OutputCode, p.No, s.UnitId, p.Id
              FROM #sample AS s
             CROSS JOIN (SELECT TOP ({rows}) ti.Id, n.No FROM doc.TableInstance AS ti CROSS JOIN #n AS n
                          WHERE ti.PeriodKey = {doc.PeriodKey.Value} AND ti.DocumentId = {doc.DocumentId} ORDER BY n.No, ti.Id) AS p;
            UPDATE STATISTICS calc.CalculationResult WITH FULLSCAN;
            UPDATE STATISTICS cfg.RowDef WITH FULLSCAN;
            -- The other tables of the report too: what other tests left in their statistics would choose the plan, and the rows it reads.
            {string.Concat(JoinedTables.Select(t => $"UPDATE STATISTICS {t} WITH FULLSCAN;"))}
            """);

    private const int OtherRuns = 5_000;

    private async Task<long> RunsAsync()
        => long.Parse((await TextsAsync("SELECT CAST(COUNT(*) AS nvarchar(20)) FROM calc.CalculationRun"))[0], CultureInfo.InvariantCulture);

    private static long RunScans(Dictionary<string, long> steps)
        => steps.Where(s => s.Key.Contains("Scan [CalculationRun] ", StringComparison.Ordinal)).Sum(s => s.Value);

    /// <summary>Runs of other projects and documents, as a database that has worked for a while holds them; added once to a database.</summary>
    private async Task OtherRunsAsync()
    {
        const string mark = "F169 runs of others";
        if ((await TextsAsync($"SELECT TOP (1) ErrorMessage FROM calc.CalculationRun WHERE ErrorMessage = N'{mark}'")).Count > 0)
        {
            return;
        }

        var projects = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            projects.Add((await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: LivePeriod, rowCount: 1)).ProjectId);
        }

        // Superseded, so that no other test takes one of them for the run of a document; their month and documents are no one's.
        await ExecuteAsync($"""
            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt, ErrorMessage)
            SELECT TOP ({OtherRuns}) CHOOSE(1 + n.No % 3, {string.Join(", ", projects)}), 199001, 8000000000 + n.No,
                   N'{CalculationRun.SupersededStatus}', '2026-01-01', '2026-01-01', N'{mark}'
              FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
             ORDER BY n.No;
            """);
    }

    private const int OtherStates = 2_000;

    /// <summary>The states of a document of others, in months that are no one's; whoever asks for them deletes them.</summary>
    /// <returns>The document.</returns>
    private async Task<long> OtherStatesAsync()
    {
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: LivePeriod, rowCount: 1);
        await ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status)
            SELECT TOP ({OtherStates}) {other.DocumentId}, {other.SheetDefId}, 100001 + n.No, 0
              FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS No FROM sys.all_columns) AS n
             ORDER BY n.No;
            """);
        return other.DocumentId;
    }

    private static readonly string[] JoinedTables =
    [
        "doc.Document", "doc.DocumentSheet", "doc.TableInstance", "doc.TableRow", "doc.CellValue", "doc.PermitSegment", "wf.ApprovalState",
        "cfg.TableDef", "cfg.SheetDef", "cfg.ColumnDef", "cfg.TemplateVersion", "dic.RegistryEntry", "calc.CalculationRun", "calc.Methodology",
        "calc.MethodologyVersion",
    ];

    /// <summary>The steps that grew most, in rows for each added result: a table that is read again for each one stands first, by name.</summary>
    private static string Grown(Dictionary<string, long> less, Dictionary<string, long> more, int added)
        => "Rows for each added result: " + string.Join("; ", more
            .Select(s => (Step: s.Key, Rows: (s.Value - less.GetValueOrDefault(s.Key)) / (double)added))
            .OrderByDescending(s => s.Rows).Take(20)
            .Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Step} {s.Rows:0.0}")));

    private static string Most(Dictionary<string, long> steps)
        => string.Join("; ", steps.OrderByDescending(s => s.Value).Take(10).Select(s => $"{s.Key} {s.Value}"));

    /// <summary>The kind of a step and the table or function it reads itself, not those of the steps under it.</summary>
    private static string StepName(XElement step)
    {
        var place = step.Elements().Where(e => e.Name.LocalName is not ("OutputList" or "RunTimeInformation"))
            .SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Object");
        return $"{(string?)step.Attribute("PhysicalOp")} {(string?)place?.Attribute("Table")} {(string?)place?.Attribute("Index")}".Trim();
    }

    /// <summary>The tables a report with the given columns reads, and the rows each kind of step of its plan reads.</summary>
    private async Task<(HashSet<string> Tables, Dictionary<string, long> Steps)> CostAsync(string columns, long documentId, int rows)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        connection.InfoMessage += (_, message) =>
        {
            foreach (Match table in Regex.Matches(message.Message, "'([^']+)'[^\\n]*?logical reads "))
            {
                tables.Add(table.Groups[1].Value);
            }
        };
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = $"""
            SET STATISTICS IO, XML ON;
            SELECT COUNT(*), SUM(CAST(CHECKSUM({columns}) AS bigint)) FROM rpt.v_CalculationResult WHERE DocumentId = {documentId};
            """;
        var steps = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount > 1)
                {
                    Assert.Equal(rows, reader.GetInt32(0));
                    continue;
                }

                foreach (var step in XDocument.Parse(reader.GetString(0)).Descendants().Where(e => e.Name.LocalName == "RelOp"))
                {
                    var name = StepName(step);
                    steps[name] = steps.GetValueOrDefault(name) + step.Elements().Where(e => e.Name.LocalName == "RunTimeInformation").Elements()
                        .Sum(e => Math.Max((long?)e.Attribute("ActualRowsRead") ?? 0, (long?)e.Attribute("ActualRows") ?? 0));
                }
            }
        }
        while (await reader.NextResultAsync());

        return (tables, steps);
    }

    /// <summary>Pages the session reads for a report, without those of making the plan and the statistics.</summary>
    private async Task<long> SessionPagesAsync(string report, int rows)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        return (await PagesOf.SmallestAsync(connection, async () =>
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = report;
            var found = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(rows, found);
            return found;
        })).Pages;
    }

    /// <summary>Value, sheet, table, row, copy, state and substance of each result, the names in one language as a report takes them.</summary>
    private Task<List<string>> PlacesAsync(long documentId, string language)
        => TextsAsync($"""
            SELECT CONCAT(CAST(r.Value AS int), N'|', ISNULL(JSON_VALUE(r.SheetNameL10n, '$.{language}'), N'-'),
                          N'|', ISNULL(JSON_VALUE(r.TableNameL10n, '$.{language}'), N'-'), N'|', ISNULL(JSON_VALUE(r.RowNameL10n, '$.{language}'), N'-'),
                          N'|', ISNULL(CAST(r.SheetCopyOrdinal AS nvarchar(10)), N'-'), N'|', ISNULL(CAST(r.Status AS nvarchar(10)), N'-'),
                          N'|', ISNULL(JSON_VALUE(r.SubstanceNameL10n, '$.{language}'), N'-'))
              FROM rpt.v_CalculationResult AS r
             WHERE r.DocumentId = {documentId} AND r.SourceRowKey = N'{SharedKey}'
             ORDER BY r.Value
            """);

    private Task<List<string>> ArchivedMarksAsync(long documentId)
        => TextsAsync($"SELECT DISTINCT CAST(IsArchived AS nvarchar(1)) FROM rpt.v_CalculationResult WHERE DocumentId = {documentId}");

    private async Task<List<string>> TextsAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var texts = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            texts.Add(reader.GetString(0));
        }

        return texts;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}
