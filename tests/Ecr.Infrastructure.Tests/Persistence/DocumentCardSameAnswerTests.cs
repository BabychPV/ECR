// tests/Ecr.Infrastructure.Tests/Persistence/DocumentCardSameAnswerTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-doc-card: the reads of the document card give the answer they gave before (<see cref="LegacyDocumentCardReads"/>), and the
/// answer that the data say. The whole card is compared in <c>DocumentCardSameAnswerApiTests</c>.
/// </summary>
/// <remarks>
/// Mutations: drop <c>IsLateEdit = 1</c> or the month from <c>LateEditColumns</c>; count no registries (<c>THEN 0</c> for every row)
/// or compare <c>DataChangedAt</c> with the wrong side in <c>MethodologyStore</c>: red. Give <c>LateEditColumns</c> its <c>DISTINCT</c>
/// back for every reader: <see cref="The_mark_reads_the_same_pages_whatever_document_its_plan_was_made_for"/> red.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-doc-card")]
public sealed class DocumentCardSameAnswerTests(SqlServerFixture sql, Xunit.Abstractions.ITestOutputHelper output)
    : IClassFixture<SqlServerFixture>
{
    private const int Month = 209305;
    private static readonly DateTime RunAt = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>How the late edits lie.</summary>
    public enum Late
    {
        /// <summary>Only edits that are not late.</summary>
        None,

        /// <summary>One.</summary>
        One,

        /// <summary>Many, in both columns.</summary>
        Many,

        /// <summary>In three months.</summary>
        SeveralMonths,

        /// <summary>Only in a month that is not the one of the card.</summary>
        AnotherMonth,
    }

    [Theory]
    [InlineData(Late.None, false, false)]
    [InlineData(Late.One, true, true)]
    [InlineData(Late.Many, true, true)]
    [InlineData(Late.SeveralMonths, true, true)]
    [InlineData(Late.AnotherMonth, false, true)]
    public async Task The_mark_of_late_edits_is_the_same_as_before(Late form, bool inMonth, bool inAnyMonth)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        var (first, second) = (document.ColumnDefIds[0], document.ColumnDefIds[1]);

        // Always there and never an answer: ordinary edits of this document, late edits of another one.
        await EditsAsync(document.DocumentId, Month, first, 3, late: false);
        await EditsAsync(other.DocumentId, Month, other.ColumnDefIds[0], 3, late: true);
        switch (form)
        {
            case Late.One:
                await EditsAsync(document.DocumentId, Month, first, 1, late: true);
                break;
            case Late.Many:
                await EditsAsync(document.DocumentId, Month, first, 700, late: true);
                await EditsAsync(document.DocumentId, Month, second, 300, late: true);
                break;
            case Late.SeveralMonths:
                foreach (var month in new[] { Month - 1, Month, Month + 1 })
                {
                    await EditsAsync(document.DocumentId, month, first, 20, late: true);
                }

                break;
            case Late.AnotherMonth:
                await EditsAsync(document.DocumentId, Month + 1, first, 20, late: true);
                break;
            case Late.None:
            default:
                break;
        }

        await using var db = sql.CreateContext();
        var store = new DocumentStore(db);
        foreach (var (period, expected) in new (int?, bool)[] { (Month, inMonth), (null, inAnyMonth) })
        {
            var before = await LegacyDocumentCardReads.LateEditColumnsAsync(db, document.DocumentId, period);
            Assert.Equal(expected, before.Count > 0);
            Assert.Equal(expected, await store.HasVisibleLateEditsAsync(
                document.DocumentId, new PeriodKeyFilter(period), default, CancellationToken.None));

            var card = await store.FindWithoutStalenessAsync(document.DocumentId, new PeriodKeyFilter(period), CancellationToken.None);
            Assert.Equal(expected, card!.HasLateEdits);
            Assert.Equal(expected, (await store.FindAsync(document.DocumentId, new PeriodKeyFilter(period), CancellationToken.None))!.HasLateEdits);

            // A reader from whom a column is hidden: only the late edits of the other columns count.
            foreach (var hidden in new[] { first, second })
            {
                Assert.Equal(before.Any(c => c != hidden), await store.HasVisibleLateEditsAsync(
                    document.DocumentId, new PeriodKeyFilter(period),
                    new DocumentListFilter(State: null, MineUserId: null, HiddenColumnDefIds: [(document.ProjectId, hidden)]), CancellationToken.None));
            }
        }
    }

    /// <summary>
    /// The mark costs a few pages for 0, 1 000 and 20 000 late edits, whichever document the plan was made for. With <c>DISTINCT</c> it
    /// depended on that: a plan made for a document with few late edits sorted all of them, one made for many stopped at the first.
    /// </summary>
    /// <param name="planForFew">The plan is made for the document without late edits; otherwise for the one with the most.</param>
    /// <remarks>
    /// Without the index named in the command the server chooses between two ways it holds for equally cheap: a seek in every month of the
    /// journal, or the journal by time until the first late edit. The second read 1 383 pages for a document without late edits, the whole
    /// journal. Which one it takes depends on the statistics, so here alone it may be green: the next test asks for the name itself.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_mark_reads_the_same_pages_whatever_document_its_plan_was_made_for(bool planForFew)
    {
        var pages = new List<(int Edits, int Pages)>();
        var documents = new List<(int Edits, long Id)>();
        foreach (var edits in new[] { 0, 1_000, 20_000 })
        {
            var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
            for (var left = edits; left > 0; left -= 1_000)
            {
                await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 1_000, late: true);
            }

            documents.Add((edits, document.DocumentId));
        }

        var recorder = new LateEditCommand();
        await using (var db = sql.CreateContext(recorder))
        {
            Assert.True(await new DocumentStore(db).HasVisibleLateEditsAsync(
                documents[^1].Id, new PeriodKeyFilter(Month), default, CancellationToken.None));
        }

        // The same command under a text of its own, so that the plan is made here, for the document chosen.
        var text = $"/* {Guid.NewGuid():N} */ {recorder.Text}";
        var first = planForFew ? documents[0] : documents[^1];
        _ = await PagesAsync(text, recorder, first.Id, documents[^1].Id);
        foreach (var (edits, id) in documents)
        {
            pages.Add((edits, await PagesAsync(text, recorder, id, documents[^1].Id)));
        }

        // A few pages for each partition of the journal's index, never the edits themselves (20 000 of them take more than 100).
        Assert.True(pages.TrueForAll(p => p.Pages <= 40), string.Join("; ", pages.Select(p => $"{p.Edits} late edits: {p.Pages} pages")));
    }

    /// <summary>The way to the late edits of a document is not left to the statistics: the card and the page of the list name the index.</summary>
    /// <param name="page">The page of the list; otherwise the card.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_late_edits_of_a_document_are_always_sought_by_their_index(bool page)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 5, late: false);
        await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 1, late: true);
        var recorder = new LateEditCommand();
        await using var db = sql.CreateContext(recorder);
        var store = new DocumentStore(db);
        foreach (var period in new[] { new PeriodKeyFilter(Month), default })
        {
            var marked = page
                ? (await store.ListAsync(document.ProjectId, period, default, new CursorRequest(10), null, CancellationToken.None)).Items.Single().HasLateEdits
                : await store.HasVisibleLateEditsAsync(document.DocumentId, period, default, CancellationToken.None);

            Assert.True(marked);
            Assert.Contains(recorder.Texts, t => t.Contains("INDEX(IX_CellChange_LateEdit), FORCESEEK", StringComparison.Ordinal));
            recorder.Texts.Clear();
        }
    }

    private async Task<int> PagesAsync(string text, LateEditCommand recorded, long documentId, long recordedId, string tables = "CellChange")
    {
        var messages = new List<string>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET STATISTICS IO ON;";
            await on.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = text;
        foreach (var parameter in recorded.Parameters)
        {
            var copy = (SqlParameter)((ICloneable)parameter).Clone();
            copy.Value = copy.Value is long id && id == recordedId ? documentId : copy.Value;
            command.Parameters.Add(copy);
        }

        await command.ExecuteNonQueryAsync();
        var reads = messages
            .SelectMany(m => Regex.Matches(m, $@"'{tables}'\.\s+Scan count \d+, logical reads (\d+)"))
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .ToList();
        Assert.True(reads.Count > 0, "No STATISTICS IO line for CellChange: " + string.Join(" | ", messages));
        return reads.Sum();
    }

    /// <summary>The command that asks for the mark, to run it again.</summary>
    private sealed class LateEditCommand : DbCommandInterceptor
    {
        public string Text { get; private set; } = string.Empty;

        public List<string> Texts { get; } = [];

        public IReadOnlyList<SqlParameter> Parameters { get; private set; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("aud.CellChange", StringComparison.Ordinal))
            {
                Text = command.CommandText;
                Texts.Add(Text);
                Parameters = [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())];
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>One command instead of two says the same of the results, for one month and for several.</summary>
    /// <param name="hasRun">Whether the month was calculated.</param>
    /// <param name="editAfter">Whether a cell changed after the run.</param>
    /// <param name="registriesAfter">How many of the three registries changed after the run.</param>
    /// <param name="stale">The answer.</param>
    [Theory]
    [InlineData(false, false, 0, false)]
    [InlineData(false, true, 3, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(true, true, 0, true)]
    [InlineData(true, false, 1, true)]
    [InlineData(true, false, 3, true)]
    [InlineData(true, true, 2, true)]
    public async Task The_freshness_of_the_results_is_the_same_as_before(bool hasRun, bool editAfter, int registriesAfter, bool stale)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Month);
        await using var db = builder.CreateContext();
        await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 5, late: true, RunAt.AddHours(-2));
        if (hasRun)
        {
            await CalculatedAsync(db, document, registriesAfter);
        }

        if (editAfter)
        {
            await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 5, late: true, RunAt.AddHours(2));
        }

        var store = new MethodologyStore(db);
        int[] months = [Month - 1, Month, Month + 1];
        foreach (var tables in new int[]?[] { null, [document.TableDefId], [document.TableDefId + 1_000_000] })
        {
            var before = await LegacyDocumentCardReads.FreshnessAsync(db, document.DocumentId, Month, tables, CancellationToken.None);
            var now = await store.GetCalculationFreshnessAsync(document.DocumentId, Month, tables, CancellationToken.None);
            Same(before, now);
            Assert.Equal(hasRun, now.CalculatedAt is not null);
            Assert.Equal(!hasRun, now.NeverCalculated);
            if (tables is null)
            {
                Assert.Equal(stale, now.IsStale);
                Assert.Equal(hasRun ? registriesAfter : 0, now.ChangedRegistryCodes.Count);
            }

            var manyBefore = await LegacyDocumentCardReads.FreshnessManyAsync(db, document.DocumentId, months, tables, CancellationToken.None);
            var manyNow = await store.GetCalculationFreshnessManyAsync(document.DocumentId, months, tables, CancellationToken.None);
            Assert.Equal(manyBefore.Keys.Order(), manyNow.Keys.Order());
            Assert.All(months, m => Same(manyBefore[m], manyNow[m]));
            Same(now, manyNow[Month]);
            Assert.All(months, m => Assert.Equal(m != Month || !hasRun, manyNow[m].NeverCalculated));
        }
    }

    /// <summary>
    /// perf-freshness-last-edit: the date of the last edit after the run is read from the journal's index alone. Every edit used to be
    /// looked up in the table for its column, which the whole document doesn't need: 0.1 to 1 s for 68 000.
    /// </summary>
    /// <param name="many">The read for several months at once.</param>
    /// <param name="planForFew">The plan is made for the document without edits; otherwise for the one with the most.</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task The_date_of_the_last_edit_is_read_from_the_index_of_the_journal(bool many, bool planForFew)
    {
        var documents = new List<(int Edits, long Id)>();
        await using var db = sql.CreateContext();
        foreach (var edits in new[] { 0, 1_000, 20_000 })
        {
            var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
            await CalculatedAsync(db, document, registriesAfter: 0);
            for (var left = edits; left > 0; left -= 1_000)
            {
                // Over four months: several partitions of the journal.
                await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 1_000, late: true, RunAt.AddDays(1 + (left / 1_000 * 5)));
            }

            documents.Add((edits, document.DocumentId));
        }

        var recorder = new LateEditCommand();
        await using (var recording = sql.CreateContext(recorder))
        {
            var store = new MethodologyStore(recording);
            var last = documents[^1].Id;
            var changed = many
                ? (await store.GetCalculationFreshnessManyAsync(last, [Month - 1, Month], null, CancellationToken.None))[Month].InputsChangedAt
                : (await store.GetCalculationFreshnessAsync(last, Month, null, CancellationToken.None)).InputsChangedAt;
            Assert.Equal(RunAt.AddDays(101), changed);
        }

        var text = $"/* {Guid.NewGuid():N} */ {recorder.Text}";
        _ = await PagesAsync(text, recorder, (planForFew ? documents[0] : documents[^1]).Id, documents[^1].Id);
        var pages = new List<(int Edits, int Pages)>();
        foreach (var (edits, id) in documents)
        {
            pages.Add((edits, await PagesAsync(text, recorder, id, documents[^1].Id)));
        }

        // A few pages for each partition of the index and one for about a hundred edits; not two for each edit, nor the whole journal.
        Assert.True(pages.TrueForAll(p => p.Pages <= 60 + (p.Edits / 50)), string.Join("; ", pages.Select(p => $"{p.Edits} edits: {p.Pages} pages")));
    }

    /// <summary>
    /// The last run was partial, and what it knows of the sheets reaches back to a sheet approved long ago. Nobody asks about that one, so
    /// the 20 000 edits between its moment and the run are not read; the same sheet not approved has to be compared with them.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "fx-submit-unseen-value")]
    public async Task An_old_approved_sheet_does_not_make_the_journal_be_read_from_its_time(bool approved)
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Month);
        await using var db = sql.CreateContext();
        await CalculatedAsync(db, document, registriesAfter: 0);
        for (var part = 1; part <= 20; part++)
        {
            await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 1_000, late: false, RunAt.AddDays(-part));
        }

        for (var neighbour = 1; neighbour <= 200; neighbour++)
        {
            await EditsAsync(document.DocumentId + (neighbour * 1_000_000L), Month, document.ColumnDefIds[0], 100, late: false, RunAt.AddDays(-1));
        }

        if (approved)
        {
            var state = new Ecr.Domain.Entities.Workflow.ApprovalState(document.DocumentId, document.SheetDefId, Month);
            state.Submit(1, RunAt.AddDays(-30));
            state.Approve(1, RunAt.AddDays(-30));
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        async Task<(int Journal, int All)> ReadAsync()
        {
            var recorder = new LateEditCommand();
            await using (var recording = sql.CreateContext(recorder))
            {
                Assert.Null((await new MethodologyStore(recording).GetCalculationFreshnessAsync(document.DocumentId, Month, null, CancellationToken.None))
                    .InputsChangedAt);
            }

            _ = await PagesAsync(recorder.Text, recorder, document.DocumentId, document.DocumentId);
            return (await PagesAsync(recorder.Text, recorder, document.DocumentId, document.DocumentId),
                await PagesAsync(recorder.Text, recorder, document.DocumentId, document.DocumentId, "[^']+"));
        }

        var full = await ReadAsync();
        var profile = $$"""{"sheets":{"{{document.SheetDefId}}":"2026-04-01T08:00:00.000","{{document.SheetDefId + 1_000_000}}":"2026-05-01T08:00:00.000"} }""";
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalculationRun SET ModulesProfileJson = {profile}, FullAsOfUtc = NULL WHERE DocumentId = {document.DocumentId} OR ProjectId = {document.ProjectId}"));
        var partial = await ReadAsync();
        var numbers = $"journal {full.Journal} -> {partial.Journal}, all {full.All} -> {partial.All} pages";
        output.WriteLine($"approved {approved}: {numbers}");

        Assert.True(approved ? partial.Journal <= full.Journal + 5 && partial.All <= full.All + 30 : partial.Journal > 100, numbers);
    }

    /// <summary>
    /// The last line of the journal isn't always the answer: the recalculation writes there too, and an edit of another table doesn't
    /// count for a reader of one. The answer is the last line that counts.
    /// </summary>
    [Fact]
    public async Task Newer_lines_that_do_not_count_are_passed_over()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Month);
        var other = await builder.BuildAsync(periodKey: Month);
        await using var db = builder.CreateContext();
        await CalculatedAsync(db, document, registriesAfter: 0);
        await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 3, late: true, RunAt.AddDays(1));
        await EditsAsync(document.DocumentId, Month, other.ColumnDefIds[0], 3, late: true, RunAt.AddDays(40));
        foreach (var origin in new[] { "Recalculation", "CalcError", "CalcErrorResolved" })
        {
            await EditsAsync(document.DocumentId, Month, document.ColumnDefIds[0], 3, late: false, RunAt.AddDays(80), origin);
        }

        var store = new MethodologyStore(db);
        foreach (var (tables, days) in new (int[]? Tables, int? Days)[]
                 { (null, 40), ([document.TableDefId], 1), ([other.TableDefId], 40), ([document.TableDefId + 1_000_000], null) })
        {
            DateTime? expected = days is { } d ? RunAt.AddDays(d) : null;
            var before = await LegacyDocumentCardReads.FreshnessAsync(db, document.DocumentId, Month, tables, CancellationToken.None);
            var now = await store.GetCalculationFreshnessAsync(document.DocumentId, Month, tables, CancellationToken.None);
            Assert.Equal(expected, now.InputsChangedAt);
            Same(before, now);
            Same(now, (await store.GetCalculationFreshnessManyAsync(document.DocumentId, [Month - 1, Month], tables, CancellationToken.None))[Month]);
        }
    }

    private static void Same(CalculationFreshness before, CalculationFreshness now)
    {
        Assert.Equal(before.CalculatedAt, now.CalculatedAt);
        Assert.Equal(before.InputsChangedAt, now.InputsChangedAt);
        Assert.Equal(before.ChangedRegistryCodes, now.ChangedRegistryCodes);
        Assert.Equal(before.IsStale, now.IsStale);
    }

    /// <summary>A current run with numbers of the document; its methodology reads three registries, some of them changed after it.</summary>
    private static async Task CalculatedAsync(EcrDbContext db, TestDocument document, int registriesAfter)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "n" });
        var methodology = new Methodology(EcrCode.Create($"SM_{tag}"), name);
        db.Methodologies.Add(methodology);
        var registries = Enumerable.Range(0, 3).Select(i =>
        {
            var registry = new RegistryDef(EcrCode.Create($"SR{i}{tag}"), name, isTemporal: false);
            registry.MarkDataChanged(i < registriesAfter ? RunAt.AddHours(i + 1) : RunAt.AddHours(-1));
            return registry;
        }).ToList();
        db.RegistryDefs.AddRange(registries);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, RunAt);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.RegistryUses.AddRange(registries.Select(r => RegistryUse.ForMethodologyFormula(version.Id, "F1", r.Id, "X")));

        var run = new CalculationRun(document.ProjectId, Month, triggeredByUserId: null, RunAt);
        run.Complete("Succeeded", RunAt.AddMinutes(1), "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await new CalculationResultStore(db, new TestClock(RunAt)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(document.DocumentId, "R-1", [new CalculationOutputValue(version.Id, null, "tons", 1m, unitId)], [])],
            CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private async Task EditsAsync(long documentId, int period, int columnDefId, int count, bool late, DateTime? at = null, string origin = "UserEdit")
    {
        await using var db = sql.CreateContext();
        var changedAt = at ?? RunAt;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange
                (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
            SELECT TOP ({count}) {changedAt}, {period}, {documentId}, 1, N'R1', {columnDefId}, N'1', N'2', 1, {origin}, {late}
              FROM sys.all_objects;
            """);
    }
}
