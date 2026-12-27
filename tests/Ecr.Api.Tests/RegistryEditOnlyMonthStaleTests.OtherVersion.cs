// tests/Ecr.Api.Tests/RegistryEditOnlyMonthStaleTests.OtherVersion.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Sheet B reads a number of A in another month, and the two months stand on two versions of the template, after a move "from month". The mark of a lost job
/// names a table of the version of its own month, which the version of B does not have.
/// </summary>
public sealed partial class RegistryEditOnlyMonthStaleTests
{
    /// <remarks>
    /// The later of the two months is moved. The move writes the sheets of the new version into the one list the document has, so both directions are asked:
    /// the reader on the new version, and the reader that stayed on the old one. The months are of an invented year, not of the present day. Mutations:
    /// <c>OldNumbersRead.OldAsync</c> passes over the tables it does not know - B is submitted with 63; <c>IncludedSheets</c> gives every month the list as
    /// it is stored - so is B in the month before the move.
    /// </remarks>
    /// <param name="read">The month whose job is lost.</param>
    /// <param name="readFrom">The month of B that is submitted.</param>
    [Theory]
    [InlineData(209905, 209906)]
    [InlineData(209906, 209905)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-of-lost-formula-job")]
    public async Task A_lost_job_of_a_month_on_another_template_version_holds_the_sheet_that_reads_it(int read, int readFrom)
    {
        const string variable = "ECR_Documents__VersionMigration__FromMonthEnabled";
        Environment.SetEnvironmentVariable(variable, "true");
        try
        {
            var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"], month: read, level: GrantLevel.Manage).ConfigureAwait(true);
            var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
            var (other, otherB) = await AddReaderMonthAsync(s, b, readFrom).ConfigureAwait(true);
            using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
            using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
            using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
            await PublishReaderAsync(app, author, s, b, MonthRead(s, other, byNumberOfMonth: false)).ConfigureAwait(true);
            await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
            await ExpectOutAsync(app, other, otherB, OutWithOneEntry).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

            await MoveAsync(app, author, s, from: Math.Max(s.PeriodKey, other.PeriodKey)).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
            var (lost, _) = await StandsNowAsync(s, otherB).ConfigureAwait(true);
            var (reader, readerB) = await StandsNowAsync(other, otherB).ConfigureAwait(true);
            Assert.NotEqual(lost.Document.TemplateVersionId, reader.Document.TemplateVersionId);
            await ExpectOutAsync(app, reader, readerB, OutWithOneEntry).ConfigureAwait(true);

            await LoseAnEditAsync(app, lost, from: Input, to: 2 * Input).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);

            await ExpectRefusedOrRightAsync(app, submitter, reader, readerB).ConfigureAwait(true);

            await SubmitAfterRecalculationAsync(app, author, submitter, lost, reader, readerB).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    /// <summary>
    /// The month of the lost job stands on the older version, was never calculated as a whole, and one of its two sheets is approved. The mark names a
    /// table that the version of the reader does not know; the button takes it away all the same, and the reader is submitted.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G22")]
    public async Task A_lost_job_of_a_partly_approved_month_without_a_run_ends_with_a_recalculation()
    {
        const string variable = "ECR_Documents__VersionMigration__FromMonthEnabled";
        Environment.SetEnvironmentVariable(variable, "true");
        try
        {
            var s = await ArrangeAsync(rowCount: 1, extra: ["Calculation.Recalculate"], month: 209905, level: GrantLevel.Manage).ConfigureAwait(true);
            var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
            var (other, otherB) = await AddReaderMonthAsync(s, b, 209906).ConfigureAwait(true);
            using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
            using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
            using var submitter = await SignInAsync(app, await PersonAsync(s, GrantLevel.Submit).ConfigureAwait(true)).ConfigureAwait(true);
            await PublishReaderAsync(app, author, s, b, MonthRead(s, other, byNumberOfMonth: false)).ConfigureAwait(true);
            await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
            await ExpectOutAsync(app, other, otherB, OutWithOneEntry).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
            await MoveAsync(app, author, s, from: other.PeriodKey).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
            var (lost, lostB) = await StandsNowAsync(s, b).ConfigureAwait(true);
            var (reader, readerB) = await StandsNowAsync(other, otherB).ConfigureAwait(true);
            Assert.NotEqual(lost.Document.TemplateVersionId, reader.Document.TemplateVersionId);
            await ExpectOutAsync(app, reader, readerB, OutWithOneEntry).ConfigureAwait(true);
            await using (var db = s.Builder.CreateContext())
            {
                var approved = new ApprovalState(s.Document.DocumentId, lostB.SheetDefId, lost.PeriodKey);
                approved.Submit(1, DateTime.UtcNow);
                approved.Approve(1, DateTime.UtcNow);
                db.ApprovalStates.Add(approved);
                _ = await db.SaveChangesAsync().ConfigureAwait(true);
            }

            await LoseAnEditAsync(app, lost, from: Input, to: 2 * Input).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
            await ExpectNoRunAsync(lost).ConfigureAwait(true);
            await ExpectRefusedOrRightAsync(app, submitter, reader, readerB).ConfigureAwait(true);

            await SubmitAfterRecalculationAsync(app, author, submitter, lost, reader, readerB).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    /// <summary>An ordinary edit in one month: the number that the other month makes of it comes by itself, though that month stands on another version.</summary>
    /// <remarks>Mutation: the changed columns keep the ids of the month they were changed in - B stays at 63, and nobody says that it is old.</remarks>
    /// <param name="read">The month that is edited.</param>
    /// <param name="readFrom">The month of B.</param>
    [Theory]
    [InlineData(209905, 209906)]
    [InlineData(209906, 209905)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-readers-on-another-version")]
    public async Task An_edit_reaches_the_month_on_another_template_version_that_reads_it(int read, int readFrom)
    {
        const string variable = "ECR_Documents__VersionMigration__FromMonthEnabled";
        Environment.SetEnvironmentVariable(variable, "true");
        try
        {
            var s = await ArrangeAsync(rowCount: 1, month: read, level: GrantLevel.Manage).ConfigureAwait(true);
            var b = await AddReaderSheetAsync(s).ConfigureAwait(true);
            var (other, otherB) = await AddReaderMonthAsync(s, b, readFrom).ConfigureAwait(true);
            using var app = new EcrApiFactory(sql) { LayoutRegistry = EmptyLayoutRegistry.Instance };
            using var author = await SignInAsync(app, s.UserName).ConfigureAwait(true);
            await PublishReaderAsync(app, author, s, b, MonthRead(s, other, byNumberOfMonth: false)).ConfigureAwait(true);
            await PatchAsync(app, author, s, 0, s.InputCode, Input).ConfigureAwait(true);
            await ExpectOutAsync(app, other, otherB, OutWithOneEntry).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
            await MoveAsync(app, author, s, from: Math.Max(s.PeriodKey, other.PeriodKey)).ConfigureAwait(true);
            await QueueIsEmptyAsync(app, s).ConfigureAwait(true);
            var (edited, _) = await StandsNowAsync(s, otherB).ConfigureAwait(true);
            var (reader, readerB) = await StandsNowAsync(other, otherB).ConfigureAwait(true);
            Assert.NotEqual(edited.Document.TemplateVersionId, reader.Document.TemplateVersionId);

            await PatchAsync(app, author, edited, 0, edited.InputCode, 2 * Input).ConfigureAwait(true);

            await ExpectOutAsync(app, reader, readerB, 2 * OutWithOneEntry).ConfigureAwait(true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    /// <summary>The months from this one on go to a copy of the version, published by the screen as the first one was; the move asks for Manage on the project.</summary>
    private static async Task MoveAsync(EcrApiFactory app, HttpClient author, Scenario s, int from)
    {
        int next;
        await using (var db = s.Builder.CreateContext())
        {
            next = await new TemplateVersionStore(db).CloneAsync(
                s.Document.TemplateVersionId, $"7.{Guid.NewGuid().GetHashCode() & 0xFFF}.0.1", 1, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false);
        }

        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                author.PostAsJsonAsync(new Uri($"/api/v1/template-versions/{next}/publish", UriKind.Relative), new { reason = "the same formulas" }))
            .ConfigureAwait(false);
        _ = await ExpectAsync(
                app, HttpStatusCode.OK,
                author.PostAsJsonAsync(
                    new Uri($"/api/v1/documents/{s.Document.DocumentId}/migrate-version", UriKind.Relative),
                    new { targetVersionId = next, mode = "Safe", dryRun = false, range = "FromMonth", fromPeriodKey = from }))
            .ConfigureAwait(false);

        // The application reads which projects are being moved every 2 seconds; until then it may refuse a submission for that reason alone.
        await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(false);
    }

    /// <summary>The month with the version, the sheets and the rows it stands on now; both sheets keep their codes.</summary>
    private static async Task<(Scenario Month, Reader B)> StandsNowAsync(Scenario month, Reader b)
    {
        await using var db = month.Builder.CreateContext();
        var codeOfB = await db.TableDefs.Where(t => t.Id == b.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        var tables = await (
            from i in db.TableInstances
            join t in db.TableDefs on i.TableDefId equals t.Id
            join x in db.SheetDefs on t.SheetDefId equals x.Id
            where i.DocumentId == month.Document.DocumentId && i.PeriodKeyValue == month.PeriodKey
            select new { InstanceId = i.Id, TableDefId = t.Id, TableCode = t.Code, SheetDefId = x.Id, x.TemplateVersionId })
            .ToListAsync().ConfigureAwait(false);
        var ofB = tables.Single(t => t.TableCode == codeOfB);
        var version = month with { Document = month.Document with { TemplateVersionId = ofB.TemplateVersionId } };
        if (tables.SingleOrDefault(t => t.TableCode != codeOfB) is { } ofA)
        {
            var columns = await db.ColumnDefs.Where(c => c.TableDefId == ofA.TableDefId).ToDictionaryAsync(c => c.Code, c => c.Id).ConfigureAwait(false);
            version = month with
            {
                Document = month.Document with
                {
                    TemplateVersionId = ofA.TemplateVersionId,
                    SheetDefId = ofA.SheetDefId,
                    TableDefId = ofA.TableDefId,
                    TableInstanceId = ofA.InstanceId,
                    ColumnDefIds = [columns[month.OtherInputCode], columns[month.InputCode]],
                },
            };
        }

        var row = await db.TableRows.Where(r => r.PeriodKeyValue == month.PeriodKey && r.TableInstanceId == ofB.InstanceId)
            .Select(r => r.Id).SingleAsync().ConfigureAwait(false);
        var column = await db.ColumnDefs.Where(c => c.TableDefId == ofB.TableDefId && c.Code == "OUT").Select(c => c.Id).SingleAsync().ConfigureAwait(false);
        return (version, new Reader(ofB.SheetDefId, ofB.TableDefId, column, row));
    }
}
