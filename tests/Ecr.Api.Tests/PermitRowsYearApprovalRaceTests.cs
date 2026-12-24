// tests/Ecr.Api.Tests/PermitRowsYearApprovalRaceTests.cs
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Permits.Bindings;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// A sheet kept once a year shows its rows in every month. January is returned to work and gets the rows of a permit while March of the
/// same sheet is being approved: March must not be approved with rows the approver has not seen.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "fx-permit-rows-year-locks")]
public sealed class PermitRowsYearApprovalRaceTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Permit-Year-Race-1!";
    private const int January = 202601;
    private const int March = 202603;
    private static readonly DateTime Before = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The rows are written first and not committed yet: the approval waits for them and is refused.</summary>
    /// <param name="seen">The request says what the approver has seen (the window of the approval does); otherwise it does not.</param>
    /// <param name="withValues">The rows bring values; otherwise they are empty and the journal of cells does not know them.</param>
    /// <param name="from">What writes the rows.</param>
    /// <param name="round">Round of the probe.</param>
    [Theory]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 1)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 2)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 3)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 4)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 5)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 6)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 7)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 8)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 9)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 10)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 11)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 12)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 13)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 14)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 15)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 16)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 17)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 18)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 19)]
    [InlineData(true, true, RowsFrom.ReturnedMonth, 20)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 1)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 2)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 3)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 4)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 5)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 6)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 7)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 8)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 9)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 10)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 11)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 12)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 13)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 14)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 15)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 16)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 17)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 18)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 19)]
    [InlineData(true, false, RowsFrom.ReturnedMonth, 20)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 1)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 2)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 3)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 4)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 5)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 6)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 7)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 8)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 9)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 10)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 11)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 12)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 13)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 14)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 15)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 16)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 17)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 18)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 19)]
    [InlineData(false, true, RowsFrom.ReturnedMonth, 20)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 1)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 2)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 3)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 4)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 5)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 6)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 7)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 8)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 9)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 10)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 11)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 12)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 13)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 14)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 15)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 16)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 17)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 18)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 19)]
    [InlineData(false, false, RowsFrom.ReturnedMonth, 20)]
    [InlineData(true, true, RowsFrom.FirstOpening, 1)]
    [InlineData(true, true, RowsFrom.FirstOpening, 2)]
    [InlineData(true, true, RowsFrom.FirstOpening, 3)]
    [InlineData(true, true, RowsFrom.FirstOpening, 4)]
    [InlineData(true, true, RowsFrom.FirstOpening, 5)]
    [InlineData(true, true, RowsFrom.FirstOpening, 6)]
    [InlineData(true, true, RowsFrom.FirstOpening, 7)]
    [InlineData(true, true, RowsFrom.FirstOpening, 8)]
    [InlineData(true, true, RowsFrom.FirstOpening, 9)]
    [InlineData(true, true, RowsFrom.FirstOpening, 10)]
    [InlineData(true, true, RowsFrom.FirstOpening, 11)]
    [InlineData(true, true, RowsFrom.FirstOpening, 12)]
    [InlineData(true, true, RowsFrom.FirstOpening, 13)]
    [InlineData(true, true, RowsFrom.FirstOpening, 14)]
    [InlineData(true, true, RowsFrom.FirstOpening, 15)]
    [InlineData(true, true, RowsFrom.FirstOpening, 16)]
    [InlineData(true, true, RowsFrom.FirstOpening, 17)]
    [InlineData(true, true, RowsFrom.FirstOpening, 18)]
    [InlineData(true, true, RowsFrom.FirstOpening, 19)]
    [InlineData(true, true, RowsFrom.FirstOpening, 20)]
    [InlineData(true, true, RowsFrom.Collection, 1)]
    [InlineData(true, true, RowsFrom.Collection, 2)]
    [InlineData(true, true, RowsFrom.Collection, 3)]
    [InlineData(true, true, RowsFrom.Collection, 4)]
    [InlineData(true, true, RowsFrom.Collection, 5)]
    [InlineData(true, true, RowsFrom.Collection, 6)]
    [InlineData(true, true, RowsFrom.Collection, 7)]
    [InlineData(true, true, RowsFrom.Collection, 8)]
    [InlineData(true, true, RowsFrom.Collection, 9)]
    [InlineData(true, true, RowsFrom.Collection, 10)]
    [InlineData(true, true, RowsFrom.Collection, 11)]
    [InlineData(true, true, RowsFrom.Collection, 12)]
    [InlineData(true, true, RowsFrom.Collection, 13)]
    [InlineData(true, true, RowsFrom.Collection, 14)]
    [InlineData(true, true, RowsFrom.Collection, 15)]
    [InlineData(true, true, RowsFrom.Collection, 16)]
    [InlineData(true, true, RowsFrom.Collection, 17)]
    [InlineData(true, true, RowsFrom.Collection, 18)]
    [InlineData(true, true, RowsFrom.Collection, 19)]
    [InlineData(true, true, RowsFrom.Collection, 20)]
    [InlineData(false, true, RowsFrom.Collection, 1)]
    [InlineData(false, true, RowsFrom.Collection, 2)]
    [InlineData(false, true, RowsFrom.Collection, 3)]
    [InlineData(false, true, RowsFrom.Collection, 4)]
    [InlineData(false, true, RowsFrom.Collection, 5)]
    [InlineData(false, true, RowsFrom.Collection, 6)]
    [InlineData(false, true, RowsFrom.Collection, 7)]
    [InlineData(false, true, RowsFrom.Collection, 8)]
    [InlineData(false, true, RowsFrom.Collection, 9)]
    [InlineData(false, true, RowsFrom.Collection, 10)]
    [InlineData(false, true, RowsFrom.Collection, 11)]
    [InlineData(false, true, RowsFrom.Collection, 12)]
    [InlineData(false, true, RowsFrom.Collection, 13)]
    [InlineData(false, true, RowsFrom.Collection, 14)]
    [InlineData(false, true, RowsFrom.Collection, 15)]
    [InlineData(false, true, RowsFrom.Collection, 16)]
    [InlineData(false, true, RowsFrom.Collection, 17)]
    [InlineData(false, true, RowsFrom.Collection, 18)]
    [InlineData(false, true, RowsFrom.Collection, 19)]
    [InlineData(false, true, RowsFrom.Collection, 20)]
    public async Task Month_is_not_approved_over_rows_that_came_meanwhile(bool seen, bool withValues, RowsFrom from, int round)
    {
        output.WriteLine($"round {round}");
        var s = await ArrangeAsync(withValues, opened: from != RowsFrom.FirstOpening).ConfigureAwait(true);
        try
        {
            var gate = new CommitGate();
            using var app = AppWith(gate);
            using var approver = await SignInAsync(app, s.UserName).ConfigureAwait(true);
            var token = seen ? await SeenAsync(approver, s).ConfigureAwait(true) : null;

            await using var scope = app.Services.CreateAsyncScope();
            using var author = from == RowsFrom.Collection
                ? await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None).ConfigureAwait(true)
                : null;
            gate.HoldFirstCommitOf(scope.ServiceProvider.GetRequiredService<EcrDbContext>());
            var creating = CreateRowsAsync(scope.ServiceProvider, s, from);
            bool waited;
            HttpResponseMessage answer;
            try
            {
                Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, creating, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));
                var approving = ApproveAsync(approver, s, token);
                waited = await WaitsForSheetAsync(approving).ConfigureAwait(true);
                gate.Release();
                answer = await approving.ConfigureAwait(true);
            }
            finally
            {
                gate.Release();
            }

            await creating.ConfigureAwait(true);
            using var _ = answer;
            var (status, mark, rows) = await StateAsync(s).ConfigureAwait(true);
            var text = $"approval {(int)answer.StatusCode}, waited {waited}; March {status}, row mark {mark}; rows {string.Join(",", rows)}\n"
                       + await answer.Content.ReadAsStringAsync().ConfigureAwait(true);
            output.WriteLine(text);

            Assert.True(rows.Count == (from == RowsFrom.Collection ? 1 : 3), $"There are no new rows, so nothing is proven. {text}\n{app.ErrorsText}");
            Assert.True(status != DocumentStatus.Approved || rows.TrueForAll(id => id > mark), $"March was approved over rows nobody saw: {text}");
            Assert.True(waited, $"The approval did not wait for the rows: {text}");
            Assert.True(answer.StatusCode == HttpStatusCode.Conflict && status == DocumentStatus.Submitted, text);
            Assert.Contains("err.ECR-DOC-0409.changedSinceSeen", text, StringComparison.Ordinal);
        }
        finally
        {
            await ResetAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The approval is first: the rows come after it, so they are late for March, which stays as it was approved.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    public async Task Permit_rows_that_come_during_the_commit_of_an_approval_are_late_for_it(int round)
    {
        output.WriteLine($"round {round}");
        var s = await ArrangeAsync(withValues: true).ConfigureAwait(true);
        try
        {
            var gate = new CommitGate();
            using var app = AppWith(gate);
            using var approver = await SignInAsync(app, s.UserName).ConfigureAwait(true);
            var token = await SeenAsync(approver, s).ConfigureAwait(true);

            gate.HoldWhen(db => db.ChangeTracker.Entries<ApprovalState>()
                .Any(e => e.Entity.DocumentId == s.Doc.DocumentId && e.Entity.Status == DocumentStatus.Approved));
            var approval = ApproveAsync(approver, s, token);
            await using var scope = app.Services.CreateAsyncScope();
            Task creating;
            try
            {
                Assert.Same(gate.Reached, await Task.WhenAny(gate.Reached, approval, Task.Delay(TimeSpan.FromMinutes(1))).ConfigureAwait(true));
                creating = scope.ServiceProvider.GetRequiredService<IMaterializationScheduler>()
                    .CreatePermitRowsAfterSheetReturnAsync(s.Doc.DocumentId, s.Doc.SheetDefId, January, CancellationToken.None);
                output.WriteLine($"the rows waited: {await WaitsForSheetAsync(creating).ConfigureAwait(true)}");
            }
            finally
            {
                gate.Release();
            }

            using var answer = await approval.ConfigureAwait(true);
            await creating.ConfigureAwait(true);
            var (status, mark, rows) = await StateAsync(s).ConfigureAwait(true);
            var text = $"approval {(int)answer.StatusCode}; March {status}, row mark {mark}; rows {string.Join(",", rows)}\n{app.ErrorsText}";
            output.WriteLine(text);
            Assert.True(answer.IsSuccessStatusCode && status == DocumentStatus.Approved, text);
            Assert.True(rows.Count == 3, text);
            Assert.True(rows.TrueForAll(id => id > mark), text);
        }
        finally
        {
            await ResetAsync(s).ConfigureAwait(true);
        }
    }

    // -- helpers ----------------------------------------------------------

    private sealed record Scenario(TestDocument Doc, string UserName);

    /// <summary>What writes new rows into January while March is being approved.</summary>
    public enum RowsFrom
    {
        /// <summary>The permit, after January was returned to work.</summary>
        ReturnedMonth,

        /// <summary>The permit, with the first opening of January.</summary>
        FirstOpening,

        /// <summary>The collection from a source: one row it did not have.</summary>
        Collection,
    }

    private async Task CreateRowsAsync(IServiceProvider services, Scenario s, RowsFrom from)
    {
        switch (from)
        {
            case RowsFrom.FirstOpening:
                await services.GetRequiredService<IRowStore>()
                    .EnsureTableInstancesAsync(s.Doc.DocumentId, new PeriodKey(January), CancellationToken.None).ConfigureAwait(false);
                break;
            case RowsFrom.Collection:
                await using (var db = Context())
                {
                    var instance = await db.TableInstances.AsNoTracking()
                        .Where(i => i.DocumentId == s.Doc.DocumentId && i.PeriodKeyValue == January).Select(i => i.Id).SingleAsync().ConfigureAwait(false);
                    await services.GetRequiredService<ICellPatcher>()
                        .ApplyIntegrationRowsAsync(
                            s.Doc.DocumentId, instance, new PeriodKey(January),
                            [new IntegrationRowUpsert("EF-1", [new IntegrationRowCell(s.Doc.ColumnDefIds[0], IntegrationValue.Text("NEW"))])],
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }

                break;
            default:
                await services.GetRequiredService<IMaterializationScheduler>()
                    .CreatePermitRowsAfterSheetReturnAsync(s.Doc.DocumentId, s.Doc.SheetDefId, January, CancellationToken.None).ConfigureAwait(false);
                break;
        }
    }

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    private EcrApiFactory AppWith(CommitGate gate) => new(sql)
    {
        ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(gate)),
    };

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private static async Task<string> SeenAsync(HttpClient client, Scenario s)
    {
        var body = await client.GetStringAsync(new Uri(
            $"/api/v1/documents/{s.Doc.DocumentId}/sheets/{s.Doc.SheetDefId}/changes-since-submission?periodKey={March}",
            UriKind.Relative)).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("token").GetString() ?? throw new InvalidOperationException(body);
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, Scenario s, string? seenChanges)
        => client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/approve", UriKind.Relative),
            new { sheetDefId = s.Doc.SheetDefId, periodKey = March, approved = true, reason = (string?)null, seenChanges });

    private async Task<(DocumentStatus Status, long? Mark, List<long> Rows)> StateAsync(Scenario s)
    {
        await using var db = Context();
        var state = await db.ApprovalStates.AsNoTracking()
            .SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == March).ConfigureAwait(false);
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == January && !r.IsDeleted
                        && db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.DocumentId == s.Doc.DocumentId))
            .OrderBy(r => r.Id).Select(r => r.Id).ToListAsync().ConfigureAwait(false);
        return (state.Status, state.ApprovedRowMark, rows);
    }

    /// <summary><c>true</c> - a session waits for a lock of a sheet; <c>false</c> - the task ended without waiting.</summary>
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

    /// <summary>A year document: January is open without rows of the permit, nobody has opened March, March is submitted.</summary>
    private async Task<Scenario> ArrangeAsync(bool withValues, bool opened = true)
    {
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var type = $"AIR{tag}";
        var sheet = await PermitBindingHarness.PrepareSheetAsync(sql, withDocument: false).ConfigureAwait(false);
        await using var h = await PermitBindingHarness.CreateAsync(sql, PermitBindingHarness.Everything).ConfigureAwait(false);
        await h.PublishEmissionsTypeAsync(type).ConfigureAwait(false);
        await h.SeedPermitAsync(
            type, $"N1{tag}", "Site A", new DateOnly(2026, 1, 1), null, true, ("S1", 12.5m, null), ("S2", 3m, null), ("S3", 7.25m, null))
            .ConfigureAwait(false);

        PermitBindingColumnRequest[] columns = withValues
            ? [new("RowKey", "Substance", sheet.Doc.ColumnDefIds[0]), new("Limit", "Limit", sheet.Doc.ColumnDefIds[1])]
            : [new("RowKey", "Substance", sheet.Doc.ColumnDefIds[0])];
        await using (var save = await h.NextRequestAsync().ConfigureAwait(false))
        {
            await save.Save.HandleAsync(
                sheet.Doc.TemplateVersionId, $"B{tag}",
                new SavePermitBindingRequest(sheet.Doc.TableDefId, type, "Emissions", "Rows", "ByFacilityPeriodEnd", null, true, columns),
                CancellationToken.None).ConfigureAwait(false);
        }

        await using var db = Context();
        var table = await db.TableDefs.SingleAsync(t => t.Id == sheet.Doc.TableDefId).ConfigureAwait(false);
        db.Entry(table).Property(t => t.LayoutKind).CurrentValue = TableLayoutKind.MonthsInColumns;
        for (byte month = 1; month <= 12; month++)
        {
            var column = new ColumnDef(table.Id, EcrCode.Create($"M{month}_{tag}"), Name($"M{month}"), 10 + month, CellDataType.Decimal);
            column.SetMonth(true, month);
            db.ColumnDefs.Add(column);
        }

        if (!withValues)
        {
            // The column does not take the text of the permit: the rows come without a single value.
            await db.Database.ExecuteSqlAsync(
                $"UPDATE cfg.ColumnDef SET DataType = {(byte)CellDataType.Bool} WHERE Id = {sheet.Doc.ColumnDefIds[0]}").ConfigureAwait(false);
        }

        var version = await db.TemplateVersions.SingleAsync(v => v.Id == sheet.Doc.TemplateVersionId).ConfigureAwait(false);
        db.Entry(version).Property(v => v.Layout).CurrentValue = TemplateLayout.YearWithMonthColumns;
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(1, Before);

        var project = new Project(
            EcrCode.Create($"PRJ{tag}"), Name("Project"), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            version.Id, PeriodKind.Monthly, await db.PeriodPolicies.Select(p => p.Id).FirstAsync().ConfigureAwait(false), "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync().ConfigureAwait(false);
        project.Activate(Before);
        var now = DateTime.UtcNow;
        for (var month = 1; month <= 12; month++)
        {
            var period = new Period(
                project.Id, new PeriodKey(202600 + month), (byte)month,
                new DateOnly(2026, month, 1), new DateOnly(2026, month, DateTime.DaysInMonth(2026, month)));
            period.AdvanceTo(PeriodState.Closed, Before);
            period.Reopen(now.AddDays(1), "correction", now);
            db.Periods.Add(period);
        }

        var document = new Document(project.Id, $"DOC{tag}", 1, Before);
        db.Documents.Add(document);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentSheets.Add(new DocumentSheet(document.Id, sheet.Doc.SheetDefId));
        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET WindowOffsetDays = {Project.MaxWindowOffsetDays} WHERE Id = {project.Id}").ConfigureAwait(false);
        await new DocumentHeaderStore(db).SaveValuesAsync(
            document.Id,
            new Dictionary<int, DocumentHeaderValueData> { [sheet.FacilityHeaderId] = new() { ValueString = "Site A" } },
            CancellationToken.None).ConfigureAwait(false);
        var userName = await NewUserAsync(db, project.Id).ConfigureAwait(false);

        // January was opened while the permit gave no rows.
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.PermitSheetBinding SET IsActive = 0 WHERE SheetTableDefId = {table.Id}").ConfigureAwait(false);
        if (opened)
        {
            using var app = new EcrApiFactory(sql);
            await using var scope = app.Services.CreateAsyncScope();
            Assert.Equal(
                1,
                await scope.ServiceProvider.GetRequiredService<IRowStore>()
                    .EnsureTableInstancesAsync(document.Id, new PeriodKey(January), CancellationToken.None).ConfigureAwait(false));
        }

        await db.Database.ExecuteSqlAsync($"UPDATE cfg.PermitSheetBinding SET IsActive = 1 WHERE SheetTableDefId = {table.Id}").ConfigureAwait(false);

        var march = new ApprovalState(document.Id, sheet.Doc.SheetDefId, March);
        march.Submit(1, now);
        db.ApprovalStates.Add(march);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Scenario(sheet.Doc with { ProjectId = project.Id, DocumentId = document.Id }, userName);
    }

    private static async Task<string> NewUserAsync(EcrDbContext db, int projectId)
    {
        var name = $"pyr_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Approver"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private async Task ResetAsync(Scenario s)
    {
        await using var db = Context();
        await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]).ConfigureAwait(false);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Stops one transaction right before its commit until it is released.</summary>
    private sealed class CommitGate : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Func<DbContext, bool>? _isTheOne;

        public Task Reached => _reached.Task;

        public void HoldWhen(Func<DbContext, bool> isTheOne) => Volatile.Write(ref _isTheOne, isTheOne);

        public void HoldFirstCommitOf(DbContext context) => HoldWhen(db => ReferenceEquals(db, context));

        public void Release() => _released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _isTheOne) is { } isTheOne && eventData.Context is { } db && isTheOne(db) && _reached.TrySetResult())
            {
                await _released.Task.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }
}
