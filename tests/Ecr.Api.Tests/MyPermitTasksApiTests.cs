// tests/Ecr.Api.Tests/MyPermitTasksApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F295: <c>GET /api/v1/me/permit-tasks</c> - the permits a person who maintains permits has to replace: used in documents, nothing follows
/// them, ended or ending within 30 days.
/// </summary>
/// <remarks>Each permit stands in a row of its own, so one document holds all the cases, and a case doesn't touch the others.</remarks>
[Collection("SqlServer")]
public sealed partial class MyPermitTasksApiTests(SqlServerFixture sql)
{
    private const string Route = "/api/v1/me/permit-tasks";
    private const string Password = "Api-Permit-Tasks-2026!";
    private const int Rows = 24;

    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task Only_used_permits_that_end_within_thirty_days_or_have_ended_are_named_the_most_urgent_first()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("IN-30", 30).ConfigureAwait(true);
        await kit.UsedAsync("IN-31", 31).ConfigureAwait(true);
        await kit.UsedAsync("IN-05", 5).ConfigureAwait(true);
        await kit.UsedAsync("ENDS-TODAY", 0).ConfigureAwait(true);
        await kit.UsedAsync("ENDED-03", -3).ConfigureAwait(true);
        await kit.PermitAsync("UNUSED", 5).ConfigureAwait(true);
        await kit.PermitAsync("UNUSED-ENDED", -3).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("DRAFT", 5, draft: true).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("ROW-DELETED", 5).ConfigureAwait(true), deleted: true).ConfigureAwait(true);
        await kit.UseInHeaderAsync(await kit.PermitAsync("IN-HEADER", 7).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowAsync(await kit.PermitAsync("ENDED-EARLY", 300, actualEnd: 9).ConfigureAwait(true)).ConfigureAwait(true);

        var (tasks, body) = await kit.TasksAsync(kit.Editor).ConfigureAwait(true);

        Assert.Equal(
            [("ENDED-03", -3), ("ENDS-TODAY", 0), ("IN-05", 5), ("IN-HEADER", 7), ("ENDED-EARLY", 9), ("IN-30", 30)], tasks);
        Assert.False(body.GetProperty("hasMore").GetBoolean());
        var first = body.GetProperty("items")[0];
        Assert.Equal(kit.TypeCode, first.GetProperty("typeCode").GetString());
        Assert.Equal("Task type", first.GetProperty("typeNameL10n").GetProperty("en").GetString());
        Assert.Equal(Today.AddDays(-3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), first.GetProperty("endsOn").GetString());
    }

    /// <summary>A replacement is an active permit of the same type and number that lasts longer; a draft of it is not one yet.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_permit_leaves_the_list_when_its_renewal_is_active_and_not_when_it_is_a_draft()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("RENEWED", 5).ConfigureAwait(true);
        await kit.PermitAsync("renewed", 370, from: 5).ConfigureAwait(true);
        await kit.UsedAsync("ENDED-RENEWED", -5).ConfigureAwait(true);
        await kit.PermitAsync("ENDED-RENEWED", 370, from: -5).ConfigureAwait(true);
        await kit.UsedAsync("DRAFT-ONLY", 5).ConfigureAwait(true);
        await kit.PermitAsync("DRAFT-ONLY", 370, from: 5, draft: true).ConfigureAwait(true);
        await kit.UsedAsync("OLD-TWIN", 5).ConfigureAwait(true);
        await kit.PermitAsync("OLD-TWIN", -400).ConfigureAwait(true);
        await kit.UsedAsync("OTHER-NUMBER", 6).ConfigureAwait(true);
        await kit.PermitAsync("OTHER-NUMBER-2", 370, from: 6).ConfigureAwait(true);

        var (tasks, _) = await kit.TasksAsync(kit.Editor).ConfigureAwait(true);

        Assert.Equal([("DRAFT-ONLY", 5), ("OLD-TWIN", 5), ("OTHER-NUMBER", 6)], tasks);
    }

    /// <summary>Documents that went on to a permit of another number don't need this one: by the history of permits, or by a later month.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_permit_leaves_the_list_when_the_document_goes_on_to_another_permit()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);

        var handedOver = await kit.PermitAsync("ROW-HANDED-OVER", 5).ConfigureAwait(true);
        await kit.FollowInRowAsync(await kit.UseInRowAsync(handedOver).ConfigureAwait(true), next, 5).ConfigureAwait(true);
        var header = await kit.PermitAsync("HEADER-HANDED-OVER", 5).ConfigureAwait(true);
        await kit.UseInHeaderAsync(header).ConfigureAwait(true);
        await kit.FollowInHeaderAsync(next, 5).ConfigureAwait(true);

        // The permit is only in the history of the row, and it is the last one there.
        var last = await kit.PermitAsync("LAST-OF-HISTORY", 8).ConfigureAwait(true);
        await kit.FollowInRowAsync(await kit.UseInRowAsync(next).ConfigureAwait(true), last, -20).ConfigureAwait(true);

        // Ended with the month before: one row has another permit since then, the other row has none.
        var monthStart = new DateOnly(Today.Year, Today.Month, 1);
        var endedDays = monthStart.DayNumber - Today.DayNumber;
        var row = await kit.UseInRowBeforeAsync(await kit.PermitAsync("NEXT-MONTH-OTHER", endedDays).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInRowAsync(next, row: row).ConfigureAwait(true);
        await kit.UseInRowBeforeAsync(await kit.PermitAsync("NEXT-MONTH-NONE", endedDays).ConfigureAwait(true)).ConfigureAwait(true);

        var (tasks, _) = await kit.TasksAsync(kit.Editor).ConfigureAwait(true);

        Assert.Equal([("NEXT-MONTH-NONE", endedDays), ("LAST-OF-HISTORY", 8)], tasks);
    }

    /// <summary>The year layout keeps the permit of a row in the first month: it is the permit of the later months too, of a late row as well.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_year_table_uses_the_permit_of_its_first_month_all_year_also_in_a_row_added_after_an_approval()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var row = await kit.UseInFirstMonthAsync(await kit.PermitAsync("YEAR", 0).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInFirstMonthAsync(await kit.PermitAsync("LATE-ROW", 1).ConfigureAwait(true)).ConfigureAwait(true);
        await kit.UseInFirstMonthAsync(await kit.PermitAsync("YEAR-HISTORY", 2).ConfigureAwait(true), history: true).ConfigureAwait(true);
        if (Today.Month > 1)
        {
            // A cell of a later month is a leftover: it neither replaces the permit of the year nor uses its own one.
            await kit.UseInRowAsync(next, row: row).ConfigureAwait(true);
            await kit.UseInRowAsync(await kit.PermitAsync("LEFTOVER", 3).ConfigureAwait(true)).ConfigureAwait(true);
        }

        await kit.KeepTheYearOnceAsync().ConfigureAwait(true);

        Assert.Equal([("YEAR", 0), ("LATE-ROW", 1), ("YEAR-HISTORY", 2)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>A copy of a sheet has permits of its own: what follows in the original doesn't replace them, and the other way round.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task A_copy_of_a_sheet_uses_its_permits_by_itself()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var next = await kit.PermitAsync("NEXT", 400).ConfigureAwait(true);
        var ofCopy = await kit.PermitAsync("OF-COPY", 4).ConfigureAwait(true);
        var ofBoth = await kit.PermitAsync("OF-ORIGINAL", 6).ConfigureAwait(true);
        var replaced = await kit.PermitAsync("REPLACED-IN-COPY", 7).ConfigureAwait(true);

        // The original goes on to another permit, by a cell of the next month and by its history; the copy does not.
        var row = await kit.UseInRowBeforeAsync(next).ConfigureAwait(true);
        await kit.UseInRowAsync(next, row: row).ConfigureAwait(true);
        await kit.FollowInRowAsync(row, next, 1).ConfigureAwait(true);
        await kit.UseInCopyAsync(row, before: ofCopy, now: null).ConfigureAwait(true);

        // The copy goes on to another permit; the original does not.
        await kit.UseInCopyAsync(await kit.UseInRowBeforeAsync(ofBoth).ConfigureAwait(true), before: ofBoth, now: next).ConfigureAwait(true);

        // Only the copy had it, and it has another one now.
        await kit.UseInCopyAsync(await kit.UseInRowAsync(next).ConfigureAwait(true), before: replaced, now: next).ConfigureAwait(true);

        Assert.Equal([("OF-COPY", 4), ("OF-ORIGINAL", 6)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    /// <summary>An ended permit is still used only where a month after its last day is open: closed years ask for nothing.</summary>
    [Theory]
    [InlineData("closed")]
    [InlineData("archived")]
    [InlineData("month before")]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task Finished_work_asks_for_no_permit(string finished)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        if (finished == "month before")
        {
            // Used in the month before only, it ended after that month, and the current month is finished.
            await kit.UseInRowBeforeAsync(await kit.PermitAsync("PAST", 0, from: -900).ConfigureAwait(true)).ConfigureAwait(true);
            await kit.CloseCurrentMonthAsync().ConfigureAwait(true);
            var (tasksBefore, _) = await kit.TasksAsync(kit.Editor).ConfigureAwait(true);
            Assert.Equal(Today.Day == 1 ? [("PAST", 0)] : [], tasksBefore);
            return;
        }

        await kit.UsedAsync("ENDED", -1).ConfigureAwait(true);
        await kit.UsedAsync("ENDING", 5).ConfigureAwait(true);
        Assert.Equal(2, (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks.Count);

        await using (var db = sql.CreateContext())
        {
            _ = finished == "closed"
                ? await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed}, ComputedGraceAt = '2000-01-02', ComputedCloseAt = '2000-01-03' WHERE ProjectId = {kit.Document.ProjectId}").ConfigureAwait(true)
                : await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {kit.Document.ProjectId}").ConfigureAwait(true);
        }

        Assert.Empty((await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task Only_who_may_change_the_permits_is_asked_and_only_about_documents_they_see()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        await kit.UsedAsync("DUE", 5).ConfigureAwait(true);

        // The right for everything, or a grant to write this type.
        Assert.Equal([("DUE", 5)], (await kit.TasksAsync(kit.Editor).ConfigureAwait(true)).Tasks);
        var granted = await kit.UserAsync(["Registry.View", "Document.View"], project: true, registry: GrantLevel.Write).ConfigureAwait(true);
        Assert.Equal([("DUE", 5)], (await kit.TasksAsync(granted).ConfigureAwait(true)).Tasks);

        // Who may only look at permits, and who changes registries but can't open the permits.
        var viewer = await kit.UserAsync(["Registry.View", "Document.View"], project: true).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, await kit.StatusAsync(viewer).ConfigureAwait(true));
        var noPage = await kit.UserAsync(["Registry.EditData", "Document.View"], project: true).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Forbidden, await kit.StatusAsync(noPage).ConfigureAwait(true));

        // The type is denied; the documents are not seen.
        var denied = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: true, registry: GrantLevel.Read, deny: true).ConfigureAwait(true);
        Assert.Empty((await kit.TasksAsync(denied).ConfigureAwait(true)).Tasks);
        var outsider = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: false).ConfigureAwait(true);
        Assert.Empty((await kit.TasksAsync(outsider).ConfigureAwait(true)).Tasks);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F295")]
    public async Task The_answer_says_that_there_are_more()
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        foreach (var day in new[] { 4, 2, 3 })
        {
            await kit.UsedAsync($"P-{day}", day).ConfigureAwait(true);
        }

        var (part, body) = await kit.TasksAsync(kit.Editor, "?limit=2").ConfigureAwait(true);
        Assert.Equal([("P-2", 2), ("P-3", 3)], part);
        Assert.True(body.GetProperty("hasMore").GetBoolean());

        var (all, whole) = await kit.TasksAsync(kit.Editor, "?limit=3").ConfigureAwait(true);
        Assert.Equal(3, all.Count);
        Assert.False(whole.GetProperty("hasMore").GetBoolean());
    }

    /// <summary>A published permit type, a document of the current month with rows for the permits, and the month before.</summary>
    internal sealed partial class Kit
    {
        private readonly SqlServerFixture _sql;
        private readonly List<string> _keys;
        private readonly TestPeriodInstance _before;
        private readonly (int Registry, int Number, int ActualEnd, int Column, int HeaderField) _ids;
        private int _row;
        private int _code;
        private (long Before, long Now)? _copy;

        private Kit(
            SqlServerFixture sql, TestDocument document, TestPeriodInstance before, List<string> keys, string typeCode,
            (int Registry, int Number, int ActualEnd, int Column, int HeaderField) ids)
        {
            _sql = sql;
            Document = document;
            _before = before;
            _keys = keys;
            TypeCode = typeCode;
            _ids = ids;
        }

        public TestDocument Document { get; }

        public string TypeCode { get; }

        public int Registry => _ids.Registry;

        public string Editor { get; private set; } = string.Empty;

        public static async Task<Kit> CreateAsync(SqlServerFixture sql)
        {
            var builder = new TestDocumentBuilder(sql.ConnectionString);
            var month = (Today.Year * 100) + Today.Month;
            var previous = Today.AddMonths(-1);
            var document = await builder.BuildAsync(month, columnCount: 1, rowCount: Rows, rowMode: TableRowMode.Mixed).ConfigureAwait(false);
            var before = await builder.AddPeriodInstanceAsync(document, new PeriodKey((previous.Year * 100) + previous.Month)).ConfigureAwait(false);

            await using var db = builder.CreateContext();
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var header = new RegistryDef(EcrCode.Create($"PRM_MT{tag}"), Text("Permit header"), isTemporal: true);
            db.RegistryDefs.Add(header);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var number = new RegistryFieldDef(header.Id, EcrCode.Create("NO"), Text("Number"), CellDataType.String, 1);
            number.AssignSystemRole("permit.number");
            var actualEnd = new RegistryFieldDef(header.Id, EcrCode.Create("ENDED"), Text("Actual end"), CellDataType.Date, 2);
            actualEnd.AssignSystemRole("permit.actualEnd");
            db.RegistryFieldDefs.AddRange(number, actualEnd);
            var type = new PermitTypeDef(EcrCode.Create($"MT{tag}"), Text("Task type"), PermitCategory.Air, header.Id);
            db.PermitTypeDefs.Add(type);
            var headerField = new HeaderFieldDef(document.TemplateVersionId, EcrCode.Create("PERMIT"), Text("Permit"), 1, CellDataType.Lookup);
            headerField.SetLookup(header.Id);
            db.HeaderFieldDefs.Add(headerField);
            var column = new ColumnDef(document.TableDefId, EcrCode.Create($"PCOL{tag}"), Text("Permit"), 2, CellDataType.Lookup);
            column.SetLookup(header.Id);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync().ConfigureAwait(false);
            type.Publish(1, DateTime.UtcNow);
            var project = await db.Projects.FirstAsync(p => p.Id == document.ProjectId).ConfigureAwait(false);
            project.Activate(DateTime.UtcNow);
            await db.SaveChangesAsync().ConfigureAwait(false);

            // Open, and by its dates too: the application under test moves the periods to the state their dates say.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Open}, ComputedOpenAt = '2000-01-01', ComputedGraceAt = '2999-01-01', ComputedCloseAt = '2999-01-02' WHERE ProjectId = {document.ProjectId}").ConfigureAwait(false);

            var keys = await db.TableRows.AsNoTracking()
                .Where(r => r.PeriodKeyValue == month && r.TableInstanceId == document.TableInstanceId)
                .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync().ConfigureAwait(false);
            var kit = new Kit(sql, document, before, keys, type.Code, (header.Id, number.Id, actualEnd.Id, column.Id, headerField.Id));
            kit.Editor = await kit.UserAsync(["Registry.View", "Registry.EditData", "Document.View"], project: true).ConfigureAwait(false);
            return kit;
        }

        /// <summary>A permit whose first day without force is <paramref name="ends"/> days from today.</summary>
        public async Task<long> PermitAsync(string number, int ends, int from = -900, bool draft = false, int? actualEnd = null)
        {
            await using var db = _sql.CreateContext();
            var code = $"E{++_code}_{Guid.NewGuid():N}"[..20].ToUpperInvariant();
            var entry = new RegistryEntry(_ids.Registry, EcrCode.Create(code), Text(number), 1, DateTime.UtcNow);
            entry.SetValidity(Today.AddDays(from), Today.AddDays(ends));
            if (draft)
            {
                entry.Deactivate();
            }

            db.RegistryEntries.Add(entry);
            await db.SaveChangesAsync().ConfigureAwait(false);
            var value = new RegistryValue(entry.Id, _ids.Number);
            value.Set(CellDataType.String, number, null);
            db.RegistryValues.Add(value);
            if (actualEnd is { } days)
            {
                var end = new RegistryValue(entry.Id, _ids.ActualEnd);
                end.Set(CellDataType.Date, Today.AddDays(days).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), null);
                db.RegistryValues.Add(end);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            return entry.Id;
        }

        public async Task UsedAsync(string number, int ends) => await UseInRowAsync(await PermitAsync(number, ends).ConfigureAwait(false)).ConfigureAwait(false);

        /// <summary>The permit in a row of the current month; the next free row when none is named. Returns the key of the row.</summary>
        public Task<string> UseInRowAsync(long permit, bool deleted = false, string? row = null)
            => CellAsync(Document.PeriodKey.Value, Document.TableInstanceId, permit, row, deleted);

        /// <summary>The same in the month before.</summary>
        public Task<string> UseInRowBeforeAsync(long permit)
            => CellAsync(_before.PeriodKey.Value, _before.TableInstanceId, permit, null, false);

        /// <summary>The permit in the first month of the year of the document, or only in the history of such a row.</summary>
        public async Task<string> UseInFirstMonthAsync(long permit, bool history = false)
        {
            var (period, instance) = Today.Month > 1
                ? (_before.PeriodKey.Value, _before.TableInstanceId)
                : (Document.PeriodKey.Value, Document.TableInstanceId);
            if (!history)
            {
                return await CellAsync(period, instance, permit, null, false).ConfigureAwait(false);
            }

            // The rows of the other months are gone: the row of the year stands in the first one.
            var row = _keys[_row++];
            await FollowInRowAsync(row, permit, -500).ConfigureAwait(false);
            await using var db = _sql.CreateContext();
            await db.TableRows.Where(r => r.TableInstanceId != instance && r.RowKeyValue == row
                                          && (r.TableInstanceId == Document.TableInstanceId || r.TableInstanceId == _before.TableInstanceId))
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.IsDeleted, true)).ConfigureAwait(false);
            return row;
        }

        /// <summary>The template keeps the year once, and the first month was approved before any of the rows existed.</summary>
        public async Task KeepTheYearOnceAsync()
        {
            await using var db = _sql.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.TemplateVersion SET Layout = {(byte)TemplateLayout.YearWithMonthColumns} WHERE Id = {Document.TemplateVersionId}").ConfigureAwait(false);
            var state = new ApprovalState(Document.DocumentId, Document.SheetDefId, Today.Month > 1 ? _before.PeriodKey.Value : Document.PeriodKey.Value);
            state.Submit(1, DateTime.UtcNow);
            state.Approve(1, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync().ConfigureAwait(false);
            long? mark = 0;
            await db.ApprovalStates.Where(a => a.DocumentId == Document.DocumentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.ApprovedRowMark, mark)).ConfigureAwait(false);
        }

        /// <summary>The same row in a copy of the sheet: a permit in the month before, and one in the current month.</summary>
        public async Task UseInCopyAsync(string row, long before, long? now)
        {
            if (_copy is null)
            {
                await using var arrange = _sql.CreateContext();
                var original = await arrange.Set<DocumentSheet>()
                    .SingleOrDefaultAsync(x => x.DocumentId == Document.DocumentId && x.SheetDefId == Document.SheetDefId).ConfigureAwait(false);
                if (original is null)
                {
                    original = new DocumentSheet(Document.DocumentId, Document.SheetDefId);
                    arrange.Add(original);
                    await arrange.SaveChangesAsync().ConfigureAwait(false);
                }

                var copy = original.CreateCopy(2);
                arrange.Add(copy);
                await arrange.SaveChangesAsync().ConfigureAwait(false);
                var ids = await new BulkCellLoader(_sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 2, CancellationToken.None).ConfigureAwait(false);
                arrange.TableInstances.AddRange(
                    new TableInstance(_before.PeriodKey, ids, Document.DocumentId, Document.TableDefId, DateTime.UtcNow, copy.Id),
                    new TableInstance(Document.PeriodKey, ids + 1, Document.DocumentId, Document.TableDefId, DateTime.UtcNow, copy.Id));
                await arrange.SaveChangesAsync().ConfigureAwait(false);
                _copy = (ids, ids + 1);
            }

            var rows = await new BulkCellLoader(_sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None).ConfigureAwait(false);
            await using (var db = _sql.CreateContext())
            {
                db.TableRows.AddRange(
                    new TableRow(_before.PeriodKey, rows, _copy.Value.Before, RowKey.Create(row), 1, DateTime.UtcNow),
                    new TableRow(Document.PeriodKey, rows + 1, _copy.Value.Now, RowKey.Create(row), 1, DateTime.UtcNow));
                await db.SaveChangesAsync().ConfigureAwait(false);
            }

            await CellAsync(_before.PeriodKey.Value, _copy.Value.Before, before, row, false).ConfigureAwait(false);
            if (now is { } permit)
            {
                await CellAsync(Document.PeriodKey.Value, _copy.Value.Now, permit, row, false).ConfigureAwait(false);
            }
        }

        public async Task UseInHeaderAsync(long permit)
        {
            await using var db = _sql.CreateContext();
            db.DocumentHeaderValues.Add(new DocumentHeaderValue(
                Document.DocumentId, _ids.HeaderField, new DocumentHeaderValueData { ValueRegistryEntryId = permit }));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task FollowInRowAsync(string row, long permit, int from)
        {
            await using var db = _sql.CreateContext();
            db.PermitSegments.Add(PermitSegment.ForRow(
                Document.DocumentId, _moved?.Table ?? Document.TableDefId, null, row, _moved?.Column ?? _ids.Column, Today.AddDays(from), permit, 1, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task FollowInHeaderAsync(long permit, int from)
        {
            await using var db = _sql.CreateContext();
            db.PermitSegments.Add(PermitSegment.ForHeader(
                Document.DocumentId, _ids.HeaderField, Today.AddDays(from), permit, 1, DateTime.UtcNow));
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        public async Task<string> UserAsync(
            string[] permissions, bool project, GrantLevel? registry = null, bool deny = false, int? registryId = null)
        {
            await using var db = _sql.CreateContext();
            var name = $"mt_{Guid.NewGuid():N}"[..20];
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            var role = new Role(EcrCode.Create($"MT_{Guid.NewGuid():N}"), Text("Permit tasks"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync().ConfigureAwait(false);
            db.RolePermissions.AddRange(permissions.Select(p => new RolePermission(role.Id, p)));
            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
            if (project)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, Document.ProjectId, GrantLevel.Read));
            }

            if (registry is { } level)
            {
                db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Registry, registryId ?? _ids.Registry, level, isDeny: deny));
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            return name;
        }

        public async Task<(List<(string Number, int Days)> Tasks, JsonElement Body)> TasksAsync(string user, string query = "")
        {
            using var app = new EcrApiFactory(_sql);
            using var client = await SignInAsync(app, user).ConfigureAwait(false);
            var shared = query.Contains("counter", StringComparison.Ordinal) ? null : await FromSharedAsync(app, client, query).ConfigureAwait(false);
            using var response = await client.GetAsync(new Uri(Route + query, UriKind.Relative)).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
            Assert.Equal(text, shared ?? text);
            if (shared is not null && user == Editor)
            {
                Assert.Equal(text, await AsOwnerAsync(client, query).ConfigureAwait(false));
            }

            var body = JsonDocument.Parse(text).RootElement.Clone();
            return ([.. body.GetProperty("items").EnumerateArray()
                .Select(i => (i.GetProperty("number").GetString()!, i.GetProperty("endsInDays").GetInt32()))], body);
        }

        /// <summary>F354: the number from the places that everybody shares. ⛔ Every test of the list also proves that this answer is the same.</summary>
        private static async Task<string> FromSharedAsync(EcrApiFactory app, HttpClient client, string query)
        {
            await ManyAskAsync(app).ConfigureAwait(false);
            using var response = await client.GetAsync(new Uri($"{Route}?counter=true{query.Replace('?', '&')}", UriKind.Relative)).ConfigureAwait(false);
            Assert.True(response.StatusCode == HttpStatusCode.OK, app.ErrorsText);
            return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        /// <summary>People with other projects have asked just now: from here on one search is for everybody.</summary>
        public static async Task ManyAskAsync(EcrApiFactory app)
        {
            var kept = app.Services.GetRequiredService<IPermitTaskPlacesCache>();
            for (var i = 0; i < PermitTaskPlacesCache.SetsForShared; i++)
            {
                await kept.GetOwnAsync(
                    $"others {i}", string.Empty, _ => Task.FromResult(new PermitTaskLook(new PermitTaskIndex([], []), [], [])), CancellationToken.None).ConfigureAwait(false);
            }
        }

        public async Task<HttpStatusCode> StatusAsync(string user)
        {
            using var app = new EcrApiFactory(_sql);
            using var client = await SignInAsync(app, user).ConfigureAwait(false);
            using var response = await client.GetAsync(new Uri(Route, UriKind.Relative)).ConfigureAwait(false);
            return response.StatusCode;
        }

        /// <summary>
        /// Signs in at <paramref name="app"/>, or at <paramref name="changed"/> made of it. The former waits for the shared search as long as it takes: on a
        /// loaded machine the number would be partial, and the tests compare it with the list.
        /// </summary>
        public static async Task<HttpClient> SignInAsync(EcrApiFactory app, string user, WebApplicationFactory<Program>? changed = null)
        {
            if (changed is null)
            {
                Assert.IsType<PermitTaskPlacesCache>(app.Services.GetRequiredService<IPermitTaskPlacesCache>()).Patience = TimeSpan.FromMinutes(1);
            }

            var client = (changed ?? app).CreateClient();
            using var login = await client.PostAsJsonAsync(
                new Uri("/api/v1/login/local", UriKind.Relative), new { userName = user, password = Password }).ConfigureAwait(false);
            Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
            return client;
        }

        private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

        private async Task<string> CellAsync(int period, long instance, long permit, string? row, bool deleted)
        {
            var key = row ?? _keys[_row++];
            var moved = instance == Document.TableInstanceId ? _moved : null;
            await using var db = _sql.CreateContext();
            var target = await db.TableRows
                .SingleAsync(r => r.PeriodKeyValue == period && r.TableInstanceId == instance && r.RowKeyValue == key).ConfigureAwait(false);
            db.CellValues.Add(new CellValue(
                new CellAddress(new PeriodKey(period), target.Id, moved?.Column ?? _ids.Column), moved?.Table ?? Document.TableDefId, new CellValueData { ValueRegistryEntryId = permit }));
            if (deleted)
            {
                target.SoftDelete(DateTime.UtcNow);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            return key;
        }
    }
}