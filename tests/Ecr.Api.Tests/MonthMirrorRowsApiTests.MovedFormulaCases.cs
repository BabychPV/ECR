// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.MovedFormulaCases.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-migration-changes-approved-month, the other states of the year: a move that changes only the formula of a shared column, 500 before and
/// 600 after it.
/// </summary>
public sealed partial class MonthMirrorMovedFormulaTests
{
    private static readonly int[] FirstThreeMonths = [1, 2, 3];

    /// <summary>
    /// A submitted month waits for a decision: it is calculated again, with a mark (B79), and refuses nothing. An approved month beside it does.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_submitted_january_takes_the_new_number_with_a_mark_unless_a_month_is_approved(bool februaryApproved)
        => MovedAsync(
            februaryApproved ? [2] : [],
            async s =>
            {
                await using var db = s.Builder.CreateContext();
                var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Jan);
                state.Submit(userId: 1, Now);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync().ConfigureAwait(false);
            },
            async (s, app, client, page, user, target) =>
            {
                var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(false);
                if (februaryApproved)
                {
                    Assert.True(status == HttpStatusCode.Conflict && shown == 500m, $"{(int)status}, {shown}: {answer}");
                    return;
                }

                Assert.True(status == HttpStatusCode.OK && shown == 600m, $"{(int)status}, {shown}: {answer} {app.ErrorsText}");
                Assert.True(await MarkedAsync(client, s).ConfigureAwait(false), "Nothing says that the submitted January has another number.");
            });

    /// <summary>With the whole year approved the move writes nothing, so it is no reason to refuse.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task An_approved_year_keeps_its_number_after_the_move()
        => MovedAsync(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
            _ => Task.CompletedTask,
            async (s, app, client, page, user, target) =>
            {
                var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(false);
                Assert.True(status == HttpStatusCode.OK && shown == 500m, $"{(int)status}, {shown}: {answer} {app.ErrorsText}");
                Assert.False(await MarkedAsync(client, s).ConfigureAwait(false));
            });

    /// <summary>
    /// The whole year was approved, the move passed, and December is returned to work and edited. The other eleven months are still approved and
    /// show the number they were approved with.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task A_month_returned_to_work_after_the_move_does_not_change_the_others()
        => MovedAsync(
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
            _ => Task.CompletedTask,
            async (s, app, client, page, user, target) =>
            {
                var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {answer} {app.ErrorsText}");

                await using var db = s.Builder.CreateContext();
                var sheet = await db.SheetDefs.Where(x => x.TemplateVersionId == target && x.Code == s.Doc.SheetCode)
                    .Select(x => x.Id).SingleAsync().ConfigureAwait(false);
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s with { Doc = s.Doc with { SheetDefId = sheet } }, 12)).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var returned = await ShownInJanuaryAsync(client, page).ConfigureAwait(false);

                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
                using var typed = await page.PatchSeenRowAsync(client, row, ("M12", "7")).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(false);
                var marked = await MarkedAsync(client, s).ConfigureAwait(false);
                var seen = $"January to November approved with 500, December returned: {returned}; after an edit of December "
                           + $"({(int)typed.StatusCode}): {shown}; January is marked: {marked}";
                output.WriteLine("MOVE-FACT " + seen);
                Assert.True(returned == 500m && shown == 500m, $"{seen}. {await StateAsync(s).ConfigureAwait(false)}");
            });

    /// <summary>A copy of the sheet has numbers and an approval of its own: an approved one keeps its number, an open one follows the version.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    [InlineData(true, 500)]
    [InlineData(false, 600)]
    public async Task A_copy_of_the_sheet_goes_by_its_own_approval(bool approved, int expected)
    {
        await MovedAsync(
            [],
            _ => Task.CompletedTask,
            async (s, app, client, page, user, target) =>
            {
                var copy = await AddCopyAsync(s, "SAMEKEY").ConfigureAwait(false);
                var row = copy.Row;
                await using var db = s.Builder.CreateContext();
                var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == MovedColumn)
                    .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
                    VALUES ({Oct}, {row}, {column}, {s.Doc.TableDefId}, 500, 1)
                    """).ConfigureAwait(false);
                if (approved)
                {
                    var state = new ApprovalState(s.Doc.DocumentId, s.Doc.SheetDefId, Oct, copy.Id);
                    state.Submit(userId: 1, Now);
                    state.Approve(1, Now);
                    db.ApprovalStates.Add(state);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                }

                var (status, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {answer} {app.ErrorsText}");
                Assert.Equal(600m, await ShownInJanuaryAsync(client, page).ConfigureAwait(false));

                var number = (await db.Database.SqlQuery<decimal?>($"""
                    SELECT v.ValueNumeric AS Value FROM doc.CellValue AS v JOIN cfg.ColumnDef AS c ON c.Id = v.ColumnDefId
                     WHERE v.PeriodKey = {Oct} AND v.TableRowId = {row} AND c.Code = {MovedColumn}
                    """).ToListAsync().ConfigureAwait(false)).Single();
                Assert.Equal(expected, number);
            }).ConfigureAwait(true);
    }

    /// <summary>The way back changes the number too: 600 was approved after the first move, and the older version would make it 500.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_move_back_to_the_older_version_is_refused_as_well()
        => MovedAsync(
            [],
            _ => Task.CompletedTask,
            async (s, app, client, page, user, target) =>
            {
                var (first, answer) = await MovedToAsync(app, client, page, user, target).ConfigureAwait(false);
                Assert.True(first == HttpStatusCode.OK, $"{(int)first}: {answer} {app.ErrorsText}");
                Assert.Equal(600m, await ShownInJanuaryAsync(client, page).ConfigureAwait(false));

                await using (var db = s.Builder.CreateContext())
                {
                    (await db.TemplateVersions.SingleAsync(v => v.Id == s.Doc.TemplateVersionId).ConfigureAwait(false)).Publish(1, Now);
                    await db.SaveChangesAsync().ConfigureAwait(false);
                    var sheet = await db.SheetDefs.Where(x => x.TemplateVersionId == target && x.Code == s.Doc.SheetCode)
                        .Select(x => x.Id).SingleAsync().ConfigureAwait(false);
                    foreach (var month in FirstThreeMonths)
                    {
                        await ApproveAsync(s with { Doc = s.Doc with { SheetDefId = sheet } }, month, markIsKnown: true).ConfigureAwait(false);
                    }
                }

                var (back, refusal) = await MovedToAsync(app, client, page, user, s.Doc.TemplateVersionId).ConfigureAwait(false);
                var shown = await ShownInJanuaryAsync(client, page).ConfigureAwait(false);
                Assert.True(back == HttpStatusCode.Conflict && shown == 600m, $"{(int)back}, {shown}: {refusal} {app.ErrorsText}");
                Assert.EndsWith("." + MovedColumn, JsonDocument.Parse(refusal).RootElement.GetProperty("columns").GetString(), StringComparison.Ordinal);
            });

    /// <summary>The check before the move asks the same number of commands for a project of 1 and of 100 documents.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-migration-changes-approved-month")]
    public Task The_check_before_the_move_does_not_ask_more_for_more_documents()
        => MovedAsync(
            [1, 2, 3],
            _ => Task.CompletedTask,
            async (s, app, _, _, user, target) =>
            {
                var one = await CheckAsync(1).ConfigureAwait(false);
                await AddDocumentsAsync(s, 99).ConfigureAwait(false);
                var hundred = await CheckAsync(100).ConfigureAwait(false);
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"MOVE-CHECK commands={one.Commands}/{hundred.Commands} pages={one.Pages}/{hundred.Pages}"));
                Assert.True(hundred.Commands <= one.Commands, $"Commands for 1 document {one.Commands}, for 100 documents {hundred.Commands}.\n{one.Text}\n{hundred.Text}");

                // The structure of a draft is kept for five seconds: on a busy machine it can be gone by the measured check, which then reads it again. What
                // grows with the documents is in every one of the three, a structure read again is not.
                async Task<(int Commands, long Pages, string Text)> CheckAsync(int documents)
                {
                    var best = await CheckOnceAsync(documents).ConfigureAwait(false);
                    for (var i = 0; i < 2; i++)
                    {
                        var next = await CheckOnceAsync(documents).ConfigureAwait(false);
                        best = next.Commands < best.Commands ? next : best;
                    }

                    return best;
                }

                async Task<(int Commands, long Pages, string Text)> CheckOnceAsync(int documents)
                {
                    using (await MoveToAsync(app, user, s, target, dryRun: true).ConfigureAwait(false))
                    {
                        // Fills the caches of the versions. The one of a draft is kept for five seconds only, so before each of the measured checks.
                    }

                    using var pages = new SessionPages(Measuring, sql.ConnectionString);
                    var text = string.Empty;
                    var seen = await MeasureAsync(async () =>
                    {
                        using var dry = await MoveToAsync(app, user, s, target, dryRun: true).ConfigureAwait(false);
                        text = await dry.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    var report = JsonDocument.Parse(text).RootElement;
                    Assert.False(report.GetProperty("canApply").GetBoolean(), text);
                    Assert.Equal(documents, report.GetProperty("documentCount").GetInt32());
                    return (seen.Total, pages.Read, seen.Format());
                }
            });

    /// <summary>
    /// More documents of the project with the number in January, January to March approved like those of the first document: with the bindings of
    /// that day. An approval without them makes the check read the present bindings of both versions, two commands for any number of documents.
    /// </summary>
    private async Task AddDocumentsAsync(Scenario s, int count)
    {
        await using var db = s.Builder.CreateContext();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == s.Doc.TableDefId && c.Code == MovedColumn)
            .Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        var documents = Enumerable.Range(1, count).Select(i => new Document(s.Doc.ProjectId, $"MORE{i}", 1, Now)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", count, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", count, CancellationToken.None).ConfigureAwait(false);
        ApprovedContent content;
        await using (var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false))
        {
            content = await new ApprovedContentStore(db).CaptureAsync(s.Doc.SheetDefId, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
        }

        for (var i = 0; i < count; i++)
        {
            db.DocumentSheets.Add(new DocumentSheet(documents[i].Id, s.Doc.SheetDefId));
            db.TableInstances.Add(new TableInstance(new PeriodKey(Jan), instance + i, documents[i].Id, s.Doc.TableDefId, Now));
            db.TableRows.Add(new TableRow(new PeriodKey(Jan), row + i, instance + i, RowKey.Create(s.RowKey), 1, Now));
            for (var month = Jan; month < Jan + 3; month++)
            {
                var state = new ApprovalState(documents[i].Id, s.Doc.SheetDefId, month);
                state.Submit(userId: 1, Now);
                state.Approve(1, Now);
                state.HoldApprovedContent(content.BindingSetId, content.RowMark);
                db.ApprovalStates.Add(state);
            }
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated)
            SELECT PeriodKey, Id, {column}, {s.Doc.TableDefId}, 500, 1 FROM doc.TableRow
             WHERE PeriodKey = {Jan} AND Id >= {row} AND Id < {row + count}
            """).ConfigureAwait(false);
    }

    private async Task MovedAsync(
        int[] approved, Func<Scenario, Task> arrange, Func<Scenario, EcrApiFactory, HttpClient, YearlyPage, string, int, Task> act)
    {
        var (target, user) = (0, string.Empty);
        try
        {
            await OnYearlyPageAsync(
                approved,
                (s, app, client, page) => act(s, app, client, page, user, target),
                beforeStart: async s =>
                {
                    (target, user) = await NextVersionAsync(s, "PLAIN", "500", "600", 500m).ConfigureAwait(false);
                    await arrange(s).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }
        finally
        {
            await ForgetYearAsync(target).ConfigureAwait(false);
        }
    }
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>Moves the document and waits for the recalculation after it.</summary>
    private protected static async Task<(HttpStatusCode Status, string Answer)> MovedToAsync(
        EcrApiFactory app, HttpClient client, YearlyPage page, string user, int target)
    {
        using var move = await MoveToAsync(app, user, page.S, target, dryRun: false).ConfigureAwait(false);
        var answer = await move.Content.ReadAsStringAsync().ConfigureAwait(false);
        await AfterTheMoveAsync(client, page).ConfigureAwait(false);
        return (move.StatusCode, answer);
    }
}
