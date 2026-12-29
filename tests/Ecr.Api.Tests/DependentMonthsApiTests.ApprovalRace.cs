using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

public abstract partial class DependentMonthsTestsBase
{
    private protected const int March = 209903;
}

/// <summary>
/// fx-approve-month-year-lock: a value common to the whole year is written from October while March is approved. The approval locks March
/// only, so the write has to hold March too: March is never approved with a number the approver has not seen.
/// </summary>
/// <remarks>
/// Mutation proof: let the save lock the sheet of its own month only (<c>PatchCellsHandler.AllInvolvedPeriods</c> without the months of the
/// year) - the approval doesn't wait and March is approved. For the other sheet: leave its steps out of <c>DependentReaderLocks.Plan</c>.
/// </remarks>
public sealed partial class DependentMonthsOwedWorkTests
{
    /// <summary>The write stands right before its commit; the approval that starts then waits for it and is refused.</summary>
    /// <param name="alias">The common column: read by a formula, or by nothing.</param>
    /// <param name="otherSheet">Its reader is a formula of another sheet, and March of that sheet is approved.</param>
    /// <param name="collected">The collection writes, not a person.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-month-year-lock")]
    [InlineData(Fuel, false, false)]
    [InlineData(Free, false, false)]
    [InlineData(Fuel, true, false)]
    [InlineData(Fuel, false, true)]
    [InlineData(Free, false, true)]
    [InlineData(Fuel, true, true)]
    public async Task Month_is_not_approved_over_a_common_value_that_is_being_written(string alias, bool otherSheet, bool collected)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: otherSheet).ConfigureAwait(true);
        var sheet = otherSheet ? s.ReaderSheet!.Value.Id : s.Doc.SheetDefId;
        if (otherSheet)
        {
            await ShowInReaderAsync(s).ConfigureAwait(true);
        }

        var approverName = await AddApproverAsync(s).ConfigureAwait(true);
        await SetStatusAsync(s, month: 3, DocumentStatus.Submitted, sheet).ConfigureAwait(true);
        var before = await StoredAsync(s, alias).ConfigureAwait(true);

        var gate = new SheetCommitGate();
        using var app = Boot(services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(gate)));
        using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        using var approver = await SignInAsync(app, approverName).ConfigureAwait(true);
        var token = await SeenAsync(approver, s, sheet).ConfigureAwait(true);

        gate.HoldNext();
        var writing = collected ? CollectAsync(app, s, alias, 77m) : SaveAsync(app, writer, s, alias, 77m);
        bool waited;
        HttpResponseMessage answer;
        try
        {
            var first = await Task.WhenAny(gate.Reached, writing, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true);
            Assert.True(first == gate.Reached, $"The write never stood before a commit with a sheet locked: {writing.Status}\n{app.ErrorsText}");
            var approving = ApproveMarchAsync(approver, s, sheet, token);
            waited = await WaitsForSheetAsync(approving).ConfigureAwait(true);
            gate.Release();
            answer = await approving.ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }

        await writing.ConfigureAwait(true);
        using var _ = answer;
        var after = await StoredAsync(s, alias).ConfigureAwait(true);
        var status = await StatusAsync(s, sheet).ConfigureAwait(true);
        var text = $"approval {(int)answer.StatusCode}, waited {waited}, March {status}; "
                   + $"{string.Join(",", before)} -> {string.Join(",", after)}\n{await answer.Content.ReadAsStringAsync().ConfigureAwait(true)}";

        Assert.True(after.Exists(c => c.Value == 77m), $"Nothing was written, so nothing is proven. {text}\n{app.ErrorsText}");
        Assert.True(status == DocumentStatus.Submitted, $"March was approved over a number nobody saw: {text}");
        Assert.True(waited, $"The approval did not wait for the write: {text}");
        Assert.True(answer.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity, text);
    }

    /// <summary>The save and the approval at the same moment, twenty times: either March is approved with the number seen, or it is not.</summary>
    /// <param name="otherSheet">March of the sheet whose formula reads the value is approved.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-month-year-lock")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_of_a_common_value_and_an_approval_at_the_same_moment_leave_the_number_seen(bool otherSheet)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: otherSheet).ConfigureAwait(true);
        var sheet = otherSheet ? s.ReaderSheet!.Value.Id : s.Doc.SheetDefId;
        if (otherSheet)
        {
            await ShowInReaderAsync(s).ConfigureAwait(true);
        }

        var approverName = await AddApproverAsync(s).ConfigureAwait(true);
        using var app = Boot();
        using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        using var approver = await SignInAsync(app, approverName).ConfigureAwait(true);
        var rounds = new List<string>();

        for (var round = 1; round <= 20; round++)
        {
            await ClearMarchAsync(s, sheet).ConfigureAwait(true);
            await SetStatusAsync(s, month: 3, DocumentStatus.Submitted, sheet).ConfigureAwait(true);
            var before = await ShownAsync(s, otherSheet).ConfigureAwait(true);
            var token = await SeenAsync(approver, s, sheet).ConfigureAwait(true);

            // Even rounds: the save goes first; odd ones: the approval. The distance changes, so that they meet in different places.
            var distance = TimeSpan.FromMilliseconds(4 * round);
            var saving = AfterAsync(round % 2 == 0 ? TimeSpan.Zero : distance, () => PatchAsync(writer, s, (Fuel, 100m + round)));
            var approving = AfterAsync(round % 2 == 0 ? distance : TimeSpan.Zero, () => ApproveMarchAsync(approver, s, sheet, token));
            using var saved = await saving.ConfigureAwait(true);
            using var approved = await approving.ConfigureAwait(true);

            // The jobs of this round end first: they may still write, and a waiting calculation would refuse the next approval by itself.
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, View).ConfigureAwait(true);
            await DocumentRecalculationWait.UntilSettledAsync(app, s.Doc.DocumentId, March).ConfigureAwait(true);
            var after = await ShownAsync(s, otherSheet).ConfigureAwait(true);
            var status = await StatusAsync(s, sheet).ConfigureAwait(true);
            rounds.Add($"{round}: save {(int)saved.StatusCode}, approval {(int)approved.StatusCode}, March {status}, {string.Join(",", before)} -> {string.Join(",", after)}");
            var text = string.Join("\n", rounds)
                       + $"\n{await saved.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{await approved.Content.ReadAsStringAsync().ConfigureAwait(true)}";
            Assert.True(approved.IsSuccessStatusCode == (status == DocumentStatus.Approved), text);
            Assert.True(status != DocumentStatus.Approved || before.SequenceEqual(after), $"Approved over a number nobody saw:\n{text}");
            Assert.True(
                status != DocumentStatus.Approved || !saved.IsSuccessStatusCode || after.Exists(c => c.Value == 100m + round),
                $"Approved over a value that was saved before and not calculated yet:\n{text}");
            Assert.True((int)saved.StatusCode < 500 && (int)approved.StatusCode < 500, $"{text}\n{app.ErrorsText}");
            Assert.True(
                !saved.IsSuccessStatusCode || after.Exists(c => c.Value == 100m + round),
                $"The sheet does not show the saved number, so the race proves nothing: {string.Join(",", after)}\n{text}\n{app.ErrorsText}");
        }

        Assert.True(
            rounds.Exists(r => r.Contains("March Approved", StringComparison.Ordinal)) && rounds.Exists(r => r.Contains("March Submitted", StringComparison.Ordinal)),
            $"Only one of the two ever won, so the race proves nothing:\n{string.Join("\n", rounds)}");
    }

    /// <summary>
    /// The value is saved and its recalculation is not in the queue yet: March of the sheet that reads it would be approved with the number of
    /// the old value, and no recalculation changes an approved month.
    /// </summary>
    /// <param name="databaseQueue">The queue in the database takes the job with the save; the one in memory takes it after the commit.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approve-month-year-lock")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Month_is_not_approved_between_a_save_and_its_recalculation(bool databaseQueue)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        var sheet = s.ReaderSheet!.Value.Id;
        await ShowInReaderAsync(s).ConfigureAwait(true);
        var approverName = await AddApproverAsync(s).ConfigureAwait(true);
        await SetStatusAsync(s, month: 3, DocumentStatus.Submitted, sheet).ConfigureAwait(true);

        var gate = new HeldEnqueue.Gate();
        using var app = Boot(services => HeldEnqueue.Register(services, gate), databaseQueue);
        using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        using var approver = await SignInAsync(app, approverName).ConfigureAwait(true);
        var token = await SeenAsync(approver, s, sheet).ConfigureAwait(true);

        gate.HoldNext($"doc{s.Doc.DocumentId}-");
        var saving = PatchAsync(writer, s, (Fuel, 77m));
        HttpResponseMessage answer;
        try
        {
            var first = await Task.WhenAny(gate.Reached, saving, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true);
            Assert.True(first == gate.Reached, $"The save queued no recalculation: {saving.Status}\n{app.ErrorsText}");
            var approving = ApproveMarchAsync(approver, s, sheet, token);
            await WaitsForSheetAsync(approving).ConfigureAwait(true);
            gate.Release();
            answer = await approving.ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }

        using var saved = await saving.ConfigureAwait(true);
        using var _ = answer;
        var text = $"save {(int)saved.StatusCode}, approval {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync().ConfigureAwait(true)}";
        Assert.True(saved.StatusCode == HttpStatusCode.OK, $"{text}\n{app.ErrorsText}");
        Assert.True(
            await StatusAsync(s, sheet).ConfigureAwait(true) == DocumentStatus.Submitted,
            $"March was approved with the number of the old value: {text}");
        Assert.True(answer.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity, text);
    }
}

public abstract partial class DependentMonthsTestsBase
{
    /// <summary>The numbers the approver sees: the common value itself, or March of the formula that reads it in the other sheet.</summary>
    private protected static async Task<List<(int Period, decimal Value)>> ShownAsync(Scenario s, bool otherSheet)
    {
        if (!otherSheet)
        {
            return await StoredAsync(s, Fuel).ConfigureAwait(false);
        }

        await using var db = s.Builder.CreateContext();
        var sheet = s.ReaderSheet!.Value.Id;
        var cells = await (
                from table in db.TableDefs.AsNoTracking()
                where table.SheetDefId == sheet
                join instance in db.TableInstances.AsNoTracking() on table.Id equals instance.TableDefId
                where instance.DocumentId == s.Doc.DocumentId && instance.PeriodKeyValue == March
                join row in db.TableRows.AsNoTracking()
                    on new { P = instance.PeriodKeyValue, I = instance.Id } equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
                join cell in db.CellValues.AsNoTracking()
                    on new { P = row.PeriodKeyValue, R = row.Id } equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
                where cell.ValueNumeric != null
                select new { cell.PeriodKeyValue, Value = cell.ValueNumeric!.Value })
            .ToListAsync().ConfigureAwait(false);
        return [.. cells.Select(c => (c.PeriodKeyValue, c.Value))];
    }

    /// <summary>March is opened, and the other sheet has a row there whose formula takes FUEL of the first row.</summary>
    private protected async Task ShowInReaderAsync(Scenario s)
    {
        await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(March)).ConfigureAwait(false);
        await using var db = s.Builder.CreateContext();
        var sheet = s.ReaderSheet!.Value.Id;
        var table = await db.TableDefs.Where(t => t.SheetDefId == sheet).Select(t => t.Id).SingleAsync().ConfigureAwait(false);
        var source = await db.SheetDefs.Where(d => d.Id == s.Doc.SheetDefId).Select(d => d.Code).SingleAsync().ConfigureAwait(false);
        var expression = $"[{source}].[{s.TableCode}].[{s.RowKeys[0]}].[{s.ColumnCodes[Fuel]}]";
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.FormulaDef SET Expression = {expression} WHERE TableDefId = {table}").ConfigureAwait(false);

        // A formula may name one row only in a table of fixed rows, and its edge names that row, as the publication writes it.
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TableDef SET RowMode = {(byte)TableRowMode.Fixed} WHERE Id = {s.Doc.TableDefId}").ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.FormulaDependency SET RowKey = {s.RowKeys[0]} WHERE FormulaDefId IN (SELECT Id FROM cfg.FormulaDef WHERE TableDefId = {table})")
            .ConfigureAwait(false);

        var key = new PeriodKey(March);
        var row = RowKey.Create("B1");
        db.RowDefs.Add(new RowDef(
            table, row, 1, new LocalizedText(new Dictionary<string, string> { ["en"] = "Reader row" }), RowKind.Item));
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var rowId = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(key, instance, s.Doc.DocumentId, table, Now));
        db.TableRows.Add(new TableRow(key, rowId, instance, row, 1, Now));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private protected static async Task<HttpResponseMessage> AfterAsync(TimeSpan wait, Func<Task<HttpResponseMessage>> call)
    {
        await Task.Delay(wait).ConfigureAwait(false);
        return await call().ConfigureAwait(false);
    }

    private protected static async Task SaveAsync(EcrApiFactory app, HttpClient client, Scenario s, string alias, decimal value)
        => _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(client, s, (alias, value))).ConfigureAwait(false);

    /// <summary>The collection writes the value into a row that is there, as October's data.</summary>
    private protected static async Task CollectAsync(EcrApiFactory app, Scenario s, string alias, decimal value)
    {
        await using var scope = app.Services.CreateAsyncScope();
        using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(false);
        _ = await scope.ServiceProvider.GetRequiredService<ICellPatcher>()
            .ApplyIntegrationRowsAsync(
                s.Doc.DocumentId, s.Doc.TableInstanceId, new PeriodKey(View),
                [new IntegrationRowUpsert(s.RowKeys[0], [new IntegrationRowCell(s.ColumnIds[alias], IntegrationValue.Number(value))])],
                CancellationToken.None)
            .ConfigureAwait(false);
    }

    private protected static Task<HttpResponseMessage> ApproveMarchAsync(HttpClient client, Scenario s, int sheetDefId, string seenChanges)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/approve", UriKind.Relative),
            new { sheetDefId, periodKey = March, approved = true, reason = (string?)null, seenChanges });

    /// <summary>The token of the list of changes, as the window of the approval gets it.</summary>
    private protected static async Task<string> SeenAsync(HttpClient client, Scenario s, int sheetDefId)
    {
        var body = await client.GetStringAsync(new Uri(
            string.Create(
                CultureInfo.InvariantCulture,
                $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{sheetDefId}/changes-since-submission?periodKey={March}"),
            UriKind.Relative)).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("token").GetString() ?? throw new InvalidOperationException(body);
    }

    private protected static async Task<DocumentStatus> StatusAsync(Scenario s, int sheetDefId)
    {
        await using var db = s.Builder.CreateContext();
        return await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == s.Doc.DocumentId && a.SheetDefId == sheetDefId && a.PeriodKey == March && a.SheetCopyId == null)
            .Select(a => a.Status).SingleAsync().ConfigureAwait(false);
    }

    /// <summary>March of the sheet starts again as never submitted.</summary>
    private protected static async Task ClearMarchAsync(Scenario s, int sheetDefId)
    {
        await using var db = s.Builder.CreateContext();
        await db.ApprovalStates
            .Where(a => a.DocumentId == s.Doc.DocumentId && a.SheetDefId == sheetDefId && a.PeriodKey == March)
            .ExecuteDeleteAsync().ConfigureAwait(false);
    }

    private protected static async Task<string> AddApproverAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var name = $"yla_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        var role = new Role(
            EcrCode.Create($"YLA{Guid.NewGuid():N}"[..14]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Approver" }));
        db.Users.Add(user);
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, s.Doc.ProjectId, GrantLevel.Approve));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }
}

public sealed partial class DependentMonthsOwedWorkTests
{
    /// <summary><c>true</c> - a session waits for the lock of a sheet; <c>false</c> - the task ended without that.</summary>
    private async Task<bool> WaitsForSheetAsync(Task other)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*) FROM sys.dm_tran_locks
            WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()
              AND resource_description LIKE '%sheet-edit%'
            """;
        for (var attempt = 0; attempt < 500 && !other.IsCompleted; attempt++)
        {
            if ((int)(await command.ExecuteScalarAsync().ConfigureAwait(false))! > 0)
            {
                return true;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Stops the next transaction that holds the lock of a sheet right before its commit, until it is released.</summary>
    private sealed class SheetCommitGate : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Reached => _reached.Task;

        public void HoldNext() => Volatile.Write(ref _armed, 1);

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _armed) == 1
                && await HoldsSheetAsync(transaction, cancellationToken).ConfigureAwait(false)
                && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                _reached.TrySetResult();
                await _released.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        private static async Task<bool> HoldsSheetAsync(DbTransaction transaction, CancellationToken ct)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                SELECT COUNT(*) FROM sys.dm_tran_locks
                WHERE request_session_id = @@SPID AND resource_type = 'APPLICATION' AND resource_description LIKE '%sheet-edit%'
                """;
            return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))! > 0;
        }
    }
}
