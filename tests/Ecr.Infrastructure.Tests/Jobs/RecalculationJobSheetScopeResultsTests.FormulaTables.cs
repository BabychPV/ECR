using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A registry that formulas of two sheets read: the freshness names the table that has not been calculated since the change.</summary>
public sealed partial class RecalculationJobSheetScopeResultsTests
{
    /// <summary>
    /// After the change both tables are named, after a run of the first sheet only that of the second one. A change after a run of one sheet names both
    /// again: nobody has seen it. A run of the document leaves out the approved second sheet, and then only its table is named.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task Only_the_table_that_was_left_out_is_named_after_a_change_of_a_registry()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var left = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        Assert.Empty(await FormulaRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        var both = await FormulaRegistriesAsync(arranged);
        Assert.Equal(
            new[] { FirstSheet(arranged, registry), SecondSheet(arranged, registry, left) }.OrderBy(r => r.TableDefId),
            both.OrderBy(r => r.TableDefId));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal([SecondSheet(arranged, registry, left)], await FormulaRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(3));
        Assert.Equal(both, await FormulaRegistriesAsync(arranged));
        Assert.Empty(await BeforeSheetRunAsync(arranged));

        await SubmitSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(4));
        Assert.Equal([SecondSheet(arranged, registry, left)], await FormulaRegistriesAsync(arranged));
    }

    /// <summary>
    /// The registry changes and the sheets are calculated one after another. The list "what to recalculate" follows the marks: a sheet that has been
    /// calculated since the change is not offered again after a run of the other one, as long as neither reads a number of the other.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H16")]
    public async Task A_sheet_calculated_since_the_change_is_not_offered_again_after_a_run_of_another_one()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        Assert.Equal(new[] { arranged.Document.TableDefId, second }.Order(), await OfferedAsMarkedAsync(arranged, registry));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal([second], await OfferedAsMarkedAsync(arranged, registry));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Empty(await OfferedAsMarkedAsync(arranged, registry));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(4));
        Assert.Equal(new[] { arranged.Document.TableDefId, second }.Order(), await OfferedAsMarkedAsync(arranged, registry));
    }

    /// <summary>
    /// Both sheets are calculated alone after the change, and the second run gave a number that the first sheet reads: that sheet has the mark, and the month
    /// stays on the list, although each table was calculated since the change. It leaves with the mark.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F216")]
    public async Task A_month_stays_on_the_list_while_a_reader_of_the_sheet_calculated_last_is_behind()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Empty(await OfferedTablesAsync(arranged, registry));

        await using (var db = arranged.Builder.CreateContext())
        {
            Assert.Equal(1, await OutOfDateMarks.MarkAsync(
                db, new TestClock(Now.AddMinutes(3).AddSeconds(1)), arranged.Document.ProjectId,
                [new(arranged.Document.DocumentId, arranged.Document.PeriodKey.Value, arranged.Document.SheetDefId)],
                CellChangeOrigins.FormulasNotWorkedOut, CancellationToken.None));
        }

        Assert.Equal(new[] { arranged.Document.TableDefId, second }.Order(), await OfferedTablesAsync(arranged, registry));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 4_000m, at: Now.AddMinutes(4));
        Assert.Equal(ModuleProfile.SheetInputsScope(arranged.Document.SheetDefId), await ScopeOfRunAsync(arranged));
        Assert.Empty(await OfferedAsMarkedAsync(arranged, registry));
    }

    /// <summary>
    /// The second sheet is approved when the registry changes, so no run of the month counts as full any more. A run of the document has calculated the
    /// first sheet all the same: only the approved one is still named, in the list as in the marks.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H16")]
    public async Task A_run_of_the_document_beside_an_approved_sheet_takes_the_open_one_off_the_list()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await SubmitSecondSheetAsync(arranged);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal([second], await OfferedAsMarkedAsync(arranged, registry));
    }

    /// <summary>
    /// The first sheet is approved, and a run asked for it calculated only its copies: the formulas of the original were left out. The list keeps the
    /// original as its mark does.
    /// </summary>
    /// <remarks>The run is written as such a job records it: without a copy the job refuses a run of an approved sheet.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H16")]
    public async Task A_run_of_the_copies_of_an_approved_sheet_leaves_the_original_on_the_list()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await SubmitSheetAsync(arranged, arranged.Document.SheetDefId);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));

        var before = Now.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
        var scope = arranged.Document.SheetDefId.ToString(CultureInfo.InvariantCulture);
        var profile = $$$"""{"modules":[],"inputsScope":"sheet:{{{scope}}}","numbersSince":{"document":"{{{before}}}","whole":"{{{before}}}"}}""";
        var (document, startedAt) = (arranged.Document.DocumentId, Now.AddMinutes(2));
        await using (var db = arranged.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE calc.CalculationRun
                   SET StartedAt = {startedAt}, FinishedAt = {startedAt}, FullAsOfUtc = {Now}, ModulesProfileJson = {profile}
                 WHERE DocumentId = {document} AND Status = N'Current'
                """));
        }

        Assert.Equal(new[] { arranged.Document.TableDefId, second }.Order(), await OfferedAsMarkedAsync(arranged, registry));
    }

    /// <summary>
    /// What a run has calculated is in its profile, up to tens of KB. The list reads it once for each run that began after the change and is not full, in one
    /// command, never for each table; where there is no such run nothing is read.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H16")]
    public async Task The_record_of_a_run_is_read_once_and_only_where_a_run_after_the_change_is_not_full()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));

        var before = await CommandsOfTheListAsync(arranged, registry);
        Assert.Empty(before.Matching(NumbersSince.ProfileKey));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        var after = await CommandsOfTheListAsync(arranged, registry);
        var record = Assert.Single(after.Matching(NumbersSince.ProfileKey));
        Assert.DoesNotContain("TableInstance", record.Text, StringComparison.Ordinal);
        Assert.Equal(before.Matching(string.Empty).Count + 1, after.Matching(string.Empty).Count);
    }

    private async Task<CommandRecorder> CommandsOfTheListAsync(Arranged arranged, string registry)
    {
        int id;
        await using (var db = arranged.Builder.CreateContext())
        {
            id = await db.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync();
        }

        var commands = new CommandRecorder();
        await using var recorded = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options);
        Assert.NotEmpty(await new RegistryImpactStore(recorded).ListImpactedForDocumentsAsync(
            id, [arranged.Document.DocumentId], CancellationToken.None));
        return commands;
    }

    /// <summary>
    /// Only the second sheet reads the registry, and it alone is recalculated after the change. No table is left out and no mark is shown, but what reads
    /// that sheet elsewhere holds the numbers of before: that is told beside the marks, until the document is calculated or nothing of the month is open.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_change_before_a_run_of_one_sheet_is_told_until_the_document_is_calculated_or_nothing_is_open()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        Assert.Empty(await BeforeSheetRunAsync(arranged)); // The table itself is named.
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Empty(await ChangedRegistriesAsync(arranged));
        Assert.Empty(await FormulaRegistriesAsync(arranged));
        Assert.Equal([registry], await BeforeSheetRunAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Empty(await BeforeSheetRunAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(4));
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 4_000m, at: Now.AddMinutes(5));
        await SubmitSheetAsync(arranged, arranged.Document.SheetDefId);
        Assert.Equal([registry], await BeforeSheetRunAsync(arranged));
        await SubmitSecondSheetAsync(arranged);
        Assert.Empty(await BeforeSheetRunAsync(arranged));
    }

    /// <summary>
    /// The registry changes while the month is being calculated: some of its numbers may be of before the change, so both tables stay named after a
    /// run of the document and after a run of one sheet alike. The next run of the document has seen the change and ends it.
    /// </summary>
    /// <param name="oneSheet">Only the first sheet was being calculated.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_change_of_a_registry_during_a_run_names_every_table_until_the_next_run(bool oneSheet)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var left = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);

        await RunJobAsync(
            arranged, SheetRequest(arranged, oneSheet ? arranged.Document.SheetDefId : null), label: 2_000m,
            during: () => ChangeRegistryAsync(arranged, registry, Now.AddMinutes(2).AddSeconds(1)), at: Now.AddMinutes(2));
        Assert.Equal(
            new[] { FirstSheet(arranged, registry), SecondSheet(arranged, registry, left) }.OrderBy(r => r.TableDefId),
            (await FormulaRegistriesAsync(arranged)).OrderBy(r => r.TableDefId));
        Assert.Empty(await BeforeSheetRunAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Empty(await FormulaRegistriesAsync(arranged));
    }

    /// <summary>
    /// The month was calculated by edits only, and its one mark about the registry names the first table that reads it. A calculation of that very sheet
    /// would take the mark away while what reads the sheet elsewhere is old, and no run before it says so: the whole document is calculated, once.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task The_first_run_after_a_change_in_a_month_calculated_by_edits_is_one_of_the_document()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await AddCalculatedCellOfSecondSheetAsync(arranged);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        await using (var db = arranged.Builder.CreateContext())
        {
            var changed = await db.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync();
            Assert.Equal(1, await RegistryMonthMarks.WriteAsync(db, changed, CancellationToken.None));
        }

        Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 1_000m, at: Now.AddMinutes(2));
        Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
        Assert.Empty(await ChangedRegistriesAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 2_000m, at: Now.AddMinutes(3));
        Assert.Equal(ModuleProfile.SheetInputsScope(arranged.SecondSheetId), await ScopeOfRunAsync(arranged));
        Assert.Empty(await BeforeSheetRunAsync(arranged));
    }

    /// <summary>
    /// As above, but the run comes before the job that marks the month: it began after the change, so a mark written later ends with it, and once it has
    /// ended no mark is written at all. The intent of the job says that a mark is to come, also while the job works; what the document does not read says nothing.
    /// </summary>
    /// <param name="claimed">The job has begun.</param>
    /// <param name="read">The document reads the registry of the intent.</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_run_of_one_sheet_before_the_month_is_marked_is_one_of_the_document(bool claimed, bool read)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await AddCalculatedCellOfSecondSheetAsync(arranged);
        await using var db = arranged.Builder.CreateContext();
        var changed = await db.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync();
        if (read)
        {
            await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        }

        var key = $"registry{(read ? changed : int.MaxValue).ToString(CultureInfo.InvariantCulture)}";
        DateTime? until = claimed ? Now.AddHours(1) : null;
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, ClaimedUntil)
            VALUES ({RecalcIntents.RegistryMonthMark}, {key}, N'', {Now}, {Now}, 0, {until})
            """);
        try
        {
            await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 1_000m, at: Now.AddMinutes(2));
        }
        finally
        {
            await db.RecalcOutbox.Where(o => o.DedupKey == key).ExecuteDeleteAsync();
        }

        Assert.Equal(
            read ? ModuleProfile.DocumentInputsScope : ModuleProfile.SheetInputsScope(arranged.Document.SheetDefId), await ScopeOfRunAsync(arranged));
        _ = await RegistryMonthMarks.WriteAsync(db, changed, CancellationToken.None);
        Assert.Empty(await ChangedRegistriesAsync(arranged));
    }

    /// <summary>
    /// A run waits for the very save that changes the registry, and begins as soon as it is committed. It has read the change, so the mark, written while the
    /// run is going on, ends with it, although the clocks of two servers could not tell which of the two came first: the run lets that time pass.
    /// </summary>
    /// <param name="oneSheet">The run is asked for a sheet that does not read the registry.</param>
    /// <param name="ahead">Milliseconds the moment of the change is ahead of the clock of the run: it is rounded up, and another server may have written it.</param>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 60)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task A_run_that_waited_for_the_change_of_a_registry_ends_its_mark(bool oneSheet, int ahead)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await AddCalculatedCellOfSecondSheetAsync(arranged);
        await using var watch = arranged.Builder.CreateContext();
        var changed = await watch.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync();
        var key = $"registry{changed.ToString(CultureInfo.InvariantCulture)}";
        var marked = 0;
        var marking = new BeforeTheStart(
            async () =>
            {
                await using var other = arranged.Builder.CreateContext();
                marked = await RegistryMonthMarks.WriteAsync(other, changed, CancellationToken.None);
            },
            "@joFree");
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(marking).Options);
        try
        {
            Task run;
            await using (var writer = arranged.Builder.CreateContext())
            {
                await using var save = await writer.Database.BeginTransactionAsync();
                await writer.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataRevision = DataRevision + 1 WHERE Id = {changed}");
                var session = await writer.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync();
                run = Task.Run(() => RunJobAsync(
                    arranged, SheetRequest(arranged, oneSheet ? arranged.Document.SheetDefId : null), label: 1_000m, context: db, live: new SystemClock()));
                var until = DateTime.UtcNow.AddSeconds(60);
                while (await watch.Database
                           .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}").SingleAsync() == 0)
                {
                    Assert.False(run.IsCompleted, "The run did not wait for the save.");
                    Assert.True(DateTime.UtcNow < until, "Nobody waits for the save.");
                    await Task.Delay(20);
                }

                var at = JournalOrder.OfRegistry(DateTime.UtcNow.AddMilliseconds(ahead));
                await writer.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE cfg.RegistryDef SET DataChangedAt = {at} WHERE Id = {changed};
                    INSERT itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
                    VALUES ({RecalcIntents.RegistryMonthMark}, {key}, N'', {at}, {at}, 0);
                    """);
                await save.CommitAsync();
            }

            await run.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await watch.RecalcOutbox.Where(o => o.DedupKey == key).ExecuteDeleteAsync();
        }

        Assert.Equal(1, marked);
        Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
        Assert.Empty(await ChangedRegistriesAsync(arranged));
    }

    /// <summary>
    /// A registry with two readers changes after the second one was approved, and the first run of the month follows: it calculates the first sheet and
    /// leaves the approved one out. The month says so and names only the table of the approved sheet, whether the mark was written before the run or while
    /// it was going on, and also after the next run.
    /// </summary>
    /// <remarks>
    /// Mutation: let the first run leave <c>FullAsOfUtc</c> empty although it left an approved sheet out - the month counts as calculated since the start of
    /// the run, red.
    /// </remarks>
    /// <param name="markFirst">The mark is written before the run; otherwise while it is going on.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task The_first_run_names_the_approved_sheet_it_left_out(bool markFirst)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var approved = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await AddCalculatedCellOfSecondSheetAsync(arranged);
        await SubmitSecondSheetAsync(arranged);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        var marked = 0;
        var marking = new BeforeTheStart(
            async () =>
            {
                await using var other = arranged.Builder.CreateContext();
                var changed = await other.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync();
                marked = await RegistryMonthMarks.WriteAsync(other, changed, CancellationToken.None);
                Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
            },
            markFirst ? "WITH (REPEATABLEREAD, FORCESEEK)" : "@joFree");
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(marking).Options))
        {
            await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m, at: Now.AddMinutes(2), context: db);
        }

        Assert.Equal(1, marked);
        await ExpectAsync();
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(3));
        await ExpectAsync();

        async Task ExpectAsync()
        {
            Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
            Assert.Equal([SecondSheet(arranged, registry, approved)], await FormulaRegistriesAsync(arranged));
            Assert.Empty(await BeforeSheetRunAsync(arranged)); // this is what would hold the open sheet
        }
    }

    /// <summary>What changed before the approval was approved with the sheet: the first run does not bring a mark for it that nobody could end.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task The_first_run_does_not_name_an_approved_sheet_for_a_change_before_its_approval()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await SubmitSecondSheetAsync(arranged);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(-1));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m, at: Now.AddMinutes(2));

        Assert.Empty(await ChangedRegistriesAsync(arranged));
    }

    /// <summary>What the second approved sheet of <see cref="The_first_run_names_only_the_approved_sheets_it_left_behind"/> is.</summary>
    public enum OtherApproved
    {
        /// <summary>Approved before the change, with a number of the formula: it is behind.</summary>
        Behind,

        /// <summary>Approved after the change: what it holds was approved with the change known.</summary>
        AfterTheChange,

        /// <summary>Approved before the change, but without a number of the formula.</summary>
        WithoutNumber,
    }

    /// <summary>
    /// Two approved sheets read a registry, and one of them is behind its change. The first run of the month leaves both out: the month is out of date for the
    /// one that is behind and does not name the other, for which nobody could end the mark. The next run says the same; a later change names both.
    /// </summary>
    /// <param name="other">What the other approved sheet is; here a copy of the first sheet, whose original stays open.</param>
    [Theory]
    [InlineData(OtherApproved.Behind)]
    [InlineData(OtherApproved.AfterTheChange)]
    [InlineData(OtherApproved.WithoutNumber)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F406")]
    public async Task The_first_run_names_only_the_approved_sheets_it_left_behind(OtherApproved other)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await AddCalculatedCellOfSecondSheetAsync(arranged);
        await SubmitSecondSheetAsync(arranged);
        var instance = await ApprovedCopyWithTableAsync(arranged);
        if (other != OtherApproved.WithoutNumber)
        {
            await AddCalculatedCellAsync(arranged, instance, arranged.Document.TableDefId, arranged.Document.ColumnDefIds[1]);
        }

        await using var db = arranged.Builder.CreateContext();
        if (other == OtherApproved.AfterTheChange)
        {
            await db.ApprovalStates.Where(a => a.DocumentId == arranged.Document.DocumentId && a.SheetCopyId != null)
                .ExecuteUpdateAsync(a => a.SetProperty(s => s.ApprovedAt, Now.AddMinutes(2)));
        }

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        int[] both = [.. new[] { second, arranged.Document.TableDefId }.Order()];
        int[] expected = other == OtherApproved.Behind ? both : [second];

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m, at: Now.AddMinutes(3));
        await ExpectAsync(expected);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(4));
        await ExpectAsync(expected);
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 3_000m, at: Now.AddMinutes(5));
        await ExpectAsync(expected);

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(6));
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 4_000m, at: Now.AddMinutes(7));
        await ExpectAsync(both);

        async Task ExpectAsync(int[] tables)
        {
            Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
            Assert.Equal(tables, (await FormulaRegistriesAsync(arranged)).Select(r => r.TableDefId ?? 0).Order());
        }
    }

    /// <summary>
    /// A year template keeps the number of a common column once, in the first month. The approved sheet of a later month shows that number and is behind the
    /// registry with it, also when its own month holds nothing. In a template of single months the number of January says nothing of May.
    /// </summary>
    /// <param name="year">The template keeps the year in one document.</param>
    /// <param name="ofMonth">The column belongs to a month, so its number in January is the one of January.</param>
    /// <param name="everyVersion">The switch of the installation: a table with months in columns keeps its common columns once a year in every template.</param>
    /// <param name="layout">Layout of the table.</param>
    /// <param name="type">Type of the column; the switch leaves a computed one of a template of single months in its own month.</param>
    /// <param name="found">The number of January is one of May too.</param>
    [Theory]
    [InlineData(true, false, false, TableLayoutKind.PerPeriodInstance, CellDataType.Decimal, true)]
    [InlineData(true, false, true, TableLayoutKind.PerPeriodInstance, CellDataType.Decimal, true)]
    [InlineData(true, false, true, TableLayoutKind.MonthsInColumns, CellDataType.Calculated, true)]
    [InlineData(true, true, false, TableLayoutKind.PerPeriodInstance, CellDataType.Decimal, false)]
    [InlineData(true, true, true, TableLayoutKind.MonthsInColumns, CellDataType.Decimal, false)]
    [InlineData(false, false, false, TableLayoutKind.PerPeriodInstance, CellDataType.Decimal, false)]
    [InlineData(false, false, true, TableLayoutKind.PerPeriodInstance, CellDataType.Decimal, false)]
    [InlineData(false, false, false, TableLayoutKind.MonthsInColumns, CellDataType.Decimal, false)]
    [InlineData(false, false, true, TableLayoutKind.MonthsInColumns, CellDataType.Decimal, true)]
    [InlineData(false, false, true, TableLayoutKind.MonthsInColumns, CellDataType.Calculated, false)]
    [InlineData(false, true, true, TableLayoutKind.MonthsInColumns, CellDataType.Decimal, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F406")]
    public async Task The_first_run_finds_the_common_number_of_a_year_in_its_first_month(
        bool year, bool ofMonth, bool everyVersion, TableLayoutKind layout, CellDataType type, bool found)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false, periodKey: 202605);
        var january = new PeriodKey(202601);
        await arranged.Builder.AddPeriodAsync(arranged.Document, january);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await using var db = arranged.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Layout = {year} WHERE Id = {arranged.Document.TemplateVersionId}");
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.TableDef SET LayoutKind = {(byte)layout} WHERE Id = {second}");
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.ColumnDef SET DataType = {(byte)type}, IsMonthColumn = {ofMonth}, MonthNumber = {(ofMonth ? 1 : (int?)null)} WHERE TableDefId = {second}");
        var column = await db.ColumnDefs.Where(c => c.TableDefId == second).Select(c => c.Id).SingleAsync();
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(january, instance, arranged.Document.DocumentId, second, Now));
        await db.SaveChangesAsync();
        await AddCalculatedCellAsync(arranged, instance, second, column, january);
        await SubmitSecondSheetAsync(arranged);
        var ofCopy = await ApprovedCopyWithTableAsync(arranged);
        await AddCalculatedCellAsync(arranged, ofCopy, arranged.Document.TableDefId, arranged.Document.ColumnDefIds[1]);

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(year || everyVersion);
        router.AllVersions.Returns(everyVersion);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m, at: Now.AddMinutes(3), router: router);

        int[] expected = found ? [.. new[] { second, arranged.Document.TableDefId }.Order()] : [arranged.Document.TableDefId];
        Assert.Equal(expected, (await FormulaRegistriesAsync(arranged)).Select(r => r.TableDefId ?? 0).Order());
    }

    /// <summary>
    /// A sheet that the first run left behind is returned to work and approved again. What was written down of the first approval says nothing of the new one:
    /// with a calculation in between the sheet is not named any more, without one it still holds the old number and keeps its mark.
    /// </summary>
    /// <param name="calculated">It was calculated while it was open.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F406")]
    public async Task A_sheet_left_behind_that_is_approved_again_is_named_only_with_its_old_number(bool calculated)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var second = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await AddCalculatedCellOfSecondSheetAsync(arranged);
        await SubmitSecondSheetAsync(arranged);
        var ofCopy = await ApprovedCopyWithTableAsync(arranged);
        await AddCalculatedCellAsync(arranged, ofCopy, arranged.Document.TableDefId, arranged.Document.ColumnDefIds[1]);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m, at: Now.AddMinutes(3));
        int[] both = [.. new[] { second, arranged.Document.TableDefId }.Order()];
        Assert.Equal(both, await NamedAsync());

        await ChangeStateAsync(s => s.Reopen(userId: 6, "again", Now.AddMinutes(4)));
        if (calculated)
        {
            await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(5));
        }

        await ChangeStateAsync(s =>
        {
            s.Submit(userId: 5, Now.AddMinutes(6));
            s.Approve(userId: 6, Now.AddMinutes(6));
        });
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(7));

        Assert.Equal(calculated ? [arranged.Document.TableDefId] : both, await NamedAsync());

        async Task<int[]> NamedAsync() => [.. (await FormulaRegistriesAsync(arranged)).Select(r => r.TableDefId ?? 0).Order()];

        async Task ChangeStateAsync(Action<ApprovalState> change)
        {
            await using var db = arranged.Builder.CreateContext();
            change(await db.ApprovalStates.SingleAsync(s => s.DocumentId == arranged.Document.DocumentId && s.SheetDefId == arranged.SecondSheetId));
            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// The last calculation was one of the whole project, from before a project was handed out to its documents. A run of one sheet after it is the first
    /// of the document, and takes over since when the month is calculated from that one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_run_of_one_sheet_after_a_run_of_the_project_tells_the_change_between_them()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await using (var db = arranged.Builder.CreateContext())
        {
            var ofProject = new CalculationRun(arranged.Document.ProjectId, arranged.Document.PeriodKey.Value, null, Now, documentId: null);
            ofProject.Complete("Succeeded", Now, null, null);
            ofProject.MakeCurrent();
            db.CalculationRuns.Add(ofProject);
            await db.SaveChangesAsync();
        }

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        Assert.Equal([registry], await ChangedRegistriesAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 1_000m, at: Now.AddMinutes(2));
        Assert.Equal([registry], await BeforeSheetRunAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(3));
        Assert.Empty(await BeforeSheetRunAsync(arranged));
    }

    /// <summary>
    /// A job of formulas of the second sheet was lost, then the first one alone is asked for: the document is calculated, so the mark of the second sheet
    /// goes with its cause and not before.
    /// </summary>
    /// <param name="calculated">The document was calculated before; otherwise the run asked for is the first one.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_lost_job_of_another_sheet_makes_a_run_of_one_sheet_one_of_the_document(bool calculated)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        if (calculated)
        {
            await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        }

        await using (var db = arranged.Builder.CreateContext())
        {
            Assert.Equal(1, await OutOfDateMarks.MarkAsync(
                db, new TestClock(Now.AddMinutes(1)), arranged.Document.ProjectId,
                [new OutOfDateMarks.SheetMonth(arranged.Document.DocumentId, arranged.Document.PeriodKey.Value, arranged.SecondSheetId)],
                CellChangeOrigins.FormulasNotWorkedOut, CancellationToken.None));
        }

        Assert.Single((await FreshnessAsync(arranged)).LostFormulaTables);
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
        Assert.Empty((await FreshnessAsync(arranged)).LostFormulaTables);
    }

    /// <summary>
    /// The header changes in a month that was calculated by edits only. The sheet with a stored number of a formula that reads the header is marked, the
    /// other one is not. A run asked for the other sheet alone calculates the document, so the mark goes with its cause and not before.
    /// </summary>
    /// <param name="readsHeader">The formula of the second sheet reads the header.</param>
    /// <param name="stored">An edit has worked it out.</param>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F122")]
    public async Task A_change_of_the_header_marks_a_month_without_a_run_where_a_formula_has_stored_a_number_of_it(bool readsHeader, bool stored)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        await AddFormulaOfSecondSheetAsync(arranged);
        if (stored)
        {
            await AddCalculatedCellOfSecondSheetAsync(arranged);
        }

        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey.Value);
        await using (var db = arranged.Builder.CreateContext())
        {
            if (readsHeader)
            {
                var formula = await db.FormulaDefs
                    .Where(f => db.TableDefs.Any(t => t.Id == f.TableDefId && t.SheetDefId == arranged.SecondSheetId)).Select(f => f.Id).SingleAsync();
                db.FormulaDependencies.Add(FormulaDependency.ForFormula(formula, 1, null, null, null, null, null, 0));
                await db.SaveChangesAsync();
            }

            var marked = readsHeader && stored;
            Assert.Equal(marked ? 1 : 0, await OutOfDateMarks.MarkAsync(
                db, new TestClock(Now.AddMinutes(1)), arranged.Document.ProjectId,
                [new(document, period, arranged.Document.SheetDefId), new(document, period, arranged.SecondSheetId)],
                CellChangeOrigins.HeaderChanged, CancellationToken.None));
            var freshness = await FreshnessAsync(arranged);
            Assert.Equal(marked ? Now.AddMinutes(1) : (DateTime?)null, freshness.HeaderChangedAt);
            Assert.Equal(marked, freshness.IsStale);
        }

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Null((await FreshnessAsync(arranged)).HeaderChangedAt);
        if (readsHeader && stored)
        {
            Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
        }
    }

    /// <summary>
    /// The second sheet is renamed in a month that was calculated by edits only: it is marked if a formula that shows the name has stored a value. A run asked
    /// for this very sheet calculates the document, because other sheets may read the value, and takes the mark away.
    /// </summary>
    /// <param name="showsName">The formula of the second sheet shows the name of the sheet.</param>
    /// <param name="stored">An edit has worked it out.</param>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task A_new_name_of_a_sheet_marks_it_where_a_formula_has_stored_the_old_one(bool showsName, bool stored)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        await AddFormulaOfSecondSheetAsync(arranged);
        if (stored)
        {
            await AddCalculatedCellOfSecondSheetAsync(arranged);
        }

        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey.Value);
        var marked = showsName && stored;
        await using (var db = arranged.Builder.CreateContext())
        {
            if (showsName)
            {
                await db.FormulaDefs
                    .Where(f => db.TableDefs.Any(t => t.Id == f.TableDefId && t.SheetDefId == arranged.SecondSheetId))
                    .ExecuteUpdateAsync(x => x.SetProperty(f => f.Expression, "IF(SheetName() = 'X', 2, 1)"));
            }

            Assert.Equal(marked ? 1 : 0, await OutOfDateMarks.MarkAsync(
                db, new TestClock(Now.AddMinutes(1)), arranged.Document.ProjectId, [new(document, period, arranged.SecondSheetId)],
                CellChangeOrigins.SheetNameChanged, CancellationToken.None));
        }

        var freshness = await FreshnessAsync(arranged);
        Assert.Equal(marked ? [Now.AddMinutes(1)] : Array.Empty<DateTime>(), freshness.RenamedSheetTables.Values);
        Assert.Equal(marked, freshness.IsStale);
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Empty((await FreshnessAsync(arranged)).RenamedSheetTables);
        if (marked)
        {
            Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
        }
    }

    /// <summary>
    /// The first sheet is approved, the registry changes, the document is calculated: every open number has seen the change, although no run of such a month
    /// counts as full. A run of one sheet after it, and another one, bring no question about the change back.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task Runs_of_one_sheet_after_a_run_of_the_document_refuse_nobody_in_a_month_with_an_approved_sheet()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await SubmitSheetAsync(arranged, arranged.Document.SheetDefId);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Empty(await ChangedRegistriesAsync(arranged));
        Assert.Empty(await BeforeSheetRunAsync(arranged));

        foreach (var minute in new[] { 3, 4 })
        {
            await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 3_000m, at: Now.AddMinutes(minute));
            Assert.Equal(ModuleProfile.SheetInputsScope(arranged.SecondSheetId), await ScopeOfRunAsync(arranged));
            Assert.Empty(await ChangedRegistriesAsync(arranged));
            Assert.Empty(await BeforeSheetRunAsync(arranged));
        }
    }

    /// <summary>
    /// The first sheet was marked as out of date and then approved. The mark makes the next calculation one of the document, and that one ends it: what is
    /// asked for after it is calculated, not the document every time.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_mark_from_before_the_approval_makes_one_run_one_of_the_document_not_every_run()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await using (var db = arranged.Builder.CreateContext())
        {
            Assert.Equal(1, await OutOfDateMarks.MarkAsync(
                db, new TestClock(Now.AddMinutes(1)), arranged.Document.ProjectId,
                [new OutOfDateMarks.SheetMonth(arranged.Document.DocumentId, arranged.Document.PeriodKey.Value, arranged.Document.SheetDefId)],
                CellChangeOrigins.MethodologyPublished, CancellationToken.None));
        }

        await SubmitSheetAsync(arranged, arranged.Document.SheetDefId);
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));

        foreach (var minute in new[] { 3, 4 })
        {
            await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 3_000m, at: Now.AddMinutes(minute));
            Assert.Equal(ModuleProfile.SheetInputsScope(arranged.SecondSheetId), await ScopeOfRunAsync(arranged));
        }
    }

    /// <summary>
    /// The document was calculated after the change without the approved first sheet; that one is open again and calculated alone. The second sheet has seen
    /// the change, so it is not named. What it read of the first one is of before all the same, and that is still told.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_run_of_the_returned_sheet_alone_does_not_name_the_sheets_calculated_before_it()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await SubmitSheetAsync(arranged, arranged.Document.SheetDefId);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(2));
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.ApprovalStates.Where(s => s.DocumentId == arranged.Document.DocumentId).ExecuteDeleteAsync();
        }

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Equal(ModuleProfile.SheetInputsScope(arranged.Document.SheetDefId), await ScopeOfRunAsync(arranged));
        Assert.Empty(await FormulaRegistriesAsync(arranged));
        Assert.Empty(await ChangedRegistriesAsync(arranged));
        Assert.Equal([registry], await BeforeSheetRunAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 4_000m, at: Now.AddMinutes(4));
        Assert.Empty(await BeforeSheetRunAsync(arranged));
    }

    /// <summary>
    /// The registry changes, and the month is calculated by the pass that follows the calculation of another month it reads. That pass calculates every formula
    /// of the month, so it has seen the change, and a run of one sheet after it brings no question about it back.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_pass_over_the_readers_of_another_month_calculates_every_formula_of_the_month()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));

        await RunJobAsync(
            arranged, SheetRequest(arranged, sheetDefId: null) with { ForeignOwnerPass = true }, label: 2_000m, at: Now.AddMinutes(2));
        Assert.Empty(await FormulaRegistriesAsync(arranged));
        Assert.Empty(await BeforeSheetRunAsync(arranged));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Empty(await FormulaRegistriesAsync(arranged));
        Assert.Empty(await BeforeSheetRunAsync(arranged));
    }

    /// <summary>What the present run of the document calculated.</summary>
    /// <summary>
    /// A run of the second sheet waits for the document, or for a registry, and the first sheet is marked in that time. The run starts after the mark, so
    /// it would end the mark without having calculated the first sheet: it has to calculate the document.
    /// </summary>
    /// <remarks>The mark is written just before the job takes its start, which it does after the wait for the document.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task A_mark_written_while_a_run_of_another_sheet_waits_makes_it_a_run_of_the_document()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        var marked = 0;
        var waiting = new BeforeTheStart(async () =>
        {
            await using var other = arranged.Builder.CreateContext();
            marked = await OutOfDateMarks.MarkAsync(
                other, new TestClock(Now.AddMinutes(1)), arranged.Document.ProjectId,
                [new(arranged.Document.DocumentId, arranged.Document.PeriodKey.Value, arranged.Document.SheetDefId)],
                CellChangeOrigins.HeaderChanged, CancellationToken.None);
        });
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(sql.ConnectionString).AddInterceptors(waiting).Options);

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.SecondSheetId), label: 2_000m, at: Now.AddMinutes(2), context: db);

        Assert.Equal(1, marked);
        Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
    }

    /// <summary>
    /// The mark of the first sheet is written before a run of the second one takes its start, and committed only when that run waits for the open changes
    /// of the document. The run has not seen the mark when it asked for one, and it is newer than the mark: it must not end it without the first sheet.
    /// </summary>
    /// <remarks>The run may be put off and tried again, as the queue does it; the result is what counts.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-B1")]
    public async Task A_mark_committed_while_a_run_of_another_sheet_waits_for_open_changes_makes_it_a_run_of_the_document()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await using var saving = arranged.Builder.CreateContext();
        await using var transaction = await saving.Database.BeginTransactionAsync();
        var marked = 0;
        var committed = false;
        var open = new BeforeTheStart(async () => marked = await OutOfDateMarks.MarkAsync(
            saving, new TestClock(Now.AddMinutes(1)), arranged.Document.ProjectId,
            [new(arranged.Document.DocumentId, arranged.Document.PeriodKey.Value, arranged.Document.SheetDefId)],
            CellChangeOrigins.HeaderChanged, CancellationToken.None));
        var release = new BeforeTheStart(
            async () =>
            {
                await transaction.CommitAsync();
                committed = true;
            },
            "@joFree");
        var options = new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(open, release).Options;
        var request = SheetRequest(arranged, arranged.SecondSheetId);

        await using (var first = new EcrDbContext(options))
        {
            try
            {
                await RunJobAsync(arranged, request, label: 2_000m, at: Now.AddMinutes(2), context: first);
            }
            catch (JobDeferredException)
            {
                await RunJobAsync(arranged, request, label: 2_000m, at: Now.AddMinutes(3));
            }
        }

        Assert.Equal(1, marked);
        Assert.True(committed, "The run has not looked for open changes of the document.");
        Assert.Equal(ModuleProfile.DocumentInputsScope, await ScopeOfRunAsync(arranged));
    }

    /// <summary>
    /// Does something once, before the job sends the command with the text; without one, before it looks whether a registry is being written: the last
    /// thing before it takes its start.
    /// </summary>
    private sealed class BeforeTheStart(Func<Task> act, string text = "WITH (REPEATABLEREAD, FORCESEEK)") : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!_done && command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                _done = true;
                await act();
            }

            return result;
        }
    }

    private static async Task<string?> ScopeOfRunAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        return ModuleProfile.ReadInputsScope(await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == arranged.Document.DocumentId && r.Status == CalculationRun.CurrentStatus)
            .Select(r => r.ModulesProfileJson)
            .SingleAsync());
    }

    /// <summary>An edit has worked the formula of the second sheet out in one row: a month without a run is marked only for such a value.</summary>
    private async Task AddCalculatedCellOfSecondSheetAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey);
        var table = await db.TableDefs.Where(t => t.SheetDefId == arranged.SecondSheetId).Select(t => t.Id).SingleAsync();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == table).Select(c => c.Id).SingleAsync();
        var instance = await db.TableInstances
            .Where(i => i.DocumentId == document && i.TableDefId == table && i.PeriodKeyValue == period.Value)
            .Select(i => i.Id)
            .SingleAsync();
        await AddCalculatedCellAsync(arranged, instance, table, column);
    }

    private async Task AddCalculatedCellAsync(Arranged arranged, long instance, int table, int column, PeriodKey? month = null)
    {
        await using var db = arranged.Builder.CreateContext();
        var period = month ?? arranged.Document.PeriodKey;
        var row = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        db.TableRows.Add(new TableRow(period, row, instance, RowKey.Create($"R{row.ToString(CultureInfo.InvariantCulture)}"), 1, Now));
        db.CellValues.Add(new CellValue(new CellAddress(period, row, column), table, new CellValueData { ValueNumeric = 1, IsCalculated = true }));
        await db.SaveChangesAsync();
    }

    private static ChangedFormulaRegistry FirstSheet(Arranged arranged, string registry)
        => new(registry, arranged.Document.TableDefId, SheetDefId: arranged.Document.SheetDefId);

    private static ChangedFormulaRegistry SecondSheet(Arranged arranged, string registry, int table)
        => new(registry, table, SheetDefId: arranged.SecondSheetId);

    /// <summary>The first sheet gets a formula that reads the registry too. Returns the table of the second one.</summary>
    private static async Task<int> AddFormulaOfFirstSheetAsync(Arranged arranged, string registry)
    {
        await using var db = arranged.Builder.CreateContext();
        var formula = new FormulaDef(arranged.Document.TableDefId, FormulaScope.Column, $"REGCOUNT('{registry}')", ExpressionDialect.Template);
        formula.AssignColumn(arranged.Document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(
            formula.Id, await db.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync(), null));
        await db.SaveChangesAsync();
        return await db.TableDefs.Where(t => t.SheetDefId == arranged.SecondSheetId).Select(t => t.Id).SingleAsync();
    }

    private static async Task<IReadOnlyList<ChangedFormulaRegistry>> FormulaRegistriesAsync(Arranged arranged)
        => (await FreshnessAsync(arranged)).FormulaRegistries;

    /// <summary><see cref="OfferedTablesAsync"/>; the marks of the month name the same ones.</summary>
    private static async Task<IReadOnlyList<int>> OfferedAsMarkedAsync(Arranged arranged, string registry)
    {
        var offered = await OfferedTablesAsync(arranged, registry);
        Assert.Equal((await FormulaRegistriesAsync(arranged)).Select(r => r.TableDefId).Order(), offered.Select(table => (int?)table));
        return offered;
    }

    /// <summary>The tables the list "what to recalculate" offers for the document, by their ids.</summary>
    private static async Task<IReadOnlyList<int>> OfferedTablesAsync(Arranged arranged, string registry)
    {
        await using var db = arranged.Builder.CreateContext();
        var id = await db.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync();
        var offered = (await new RegistryImpactStore(db).ListImpactedForDocumentsAsync(id, [arranged.Document.DocumentId], CancellationToken.None))
            .Where(r => r.PeriodKey == arranged.Document.PeriodKey.Value && r.FormulaTable is not null)
            .Select(r => r.FormulaTable!)
            .ToList();
        int[] sheets = [arranged.Document.SheetDefId, arranged.SecondSheetId];
        var tables = await (
                from table in db.TableDefs
                where sheets.Contains(table.SheetDefId)
                join sheet in db.SheetDefs on table.SheetDefId equals sheet.Id
                select new { table.Id, Name = sheet.Code + "." + table.Code })
            .ToListAsync();
        var ids = tables.Where(t => offered.Contains(t.Name)).Select(t => t.Id).Order().ToList();
        Assert.Equal(offered.Count, ids.Count);
        return ids;
    }

    private static async Task<IReadOnlyList<string>> BeforeSheetRunAsync(Arranged arranged)
        => (await FreshnessAsync(arranged)).RegistriesBeforeSheetRun;

    /// <summary>The answer for the month, the same as the one for several months.</summary>
    private static async Task<CalculationFreshness> FreshnessAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey.Value);
        var one = await new MethodologyStore(db).GetCalculationFreshnessAsync(document, period, null, CancellationToken.None);
        var many = await new MethodologyStore(db).GetCalculationFreshnessManyAsync(document, [period], null, CancellationToken.None);
        Assert.Equal(one.FormulaRegistries, many[period].FormulaRegistries);
        Assert.Equal(one.RegistriesBeforeSheetRun, many[period].RegistriesBeforeSheetRun);
        Assert.Equal(one.HeaderChangedAt, many[period].HeaderChangedAt);
        Assert.Equal(one.RenamedSheetTables, many[period].RenamedSheetTables);
        return one;
    }
}
