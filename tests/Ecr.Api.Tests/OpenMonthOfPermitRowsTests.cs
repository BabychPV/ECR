using System.Data.Common;
using System.Globalization;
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
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// The rows of a sheet kept once a year come from a permit. January is open; a person opens February for the first time.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "fx-open-month-of-permit-rows")]
public sealed partial class OpenMonthOfPermitRowsTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const string Password = "Open-Month-Permit-1!";
    private const int January = 202601;
    private const int February = 202602;
    private static readonly DateTime Before = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The permit did not change: February has the rows of January, each once, with the limits of the permit.</summary>
    /// <param name="year">A sheet kept once a year; otherwise every month has its own rows (control).</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task February_opens_with_the_rows_and_limits_of_the_permit(bool year)
    {
        var s = await ArrangeAsync(year);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            using var person = await SignInAsync(app, s);

            var february = await OpenedAsync(app, person, s, February);

            Assert.Equal(await PageAsync(person, s, January), february);
            Assert.Equal([Row(s, 0, 12.5m), Row(s, 1, 3m), Row(s, 2, 7.25m)], february);
            Assert.Equal(s.RowKeys.Order(), await RowsAsync(s, February));
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>
    /// The permit gives another limit and one more row since January was opened. A month that opens now gets the same as a month that was
    /// open and is refreshed from the permit: the same rows and cells, on the pages and in the tables.
    /// </summary>
    /// <param name="year">A sheet kept once a year; otherwise every month has its own rows (control).</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_opening_gives_the_same_as_a_refresh_of_an_open_month(bool year)
    {
        var s = await ArrangeAsync(year, documents: 2);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            var refreshed = s with { DocumentId = s.Others[0] };
            await OpenAsync(app, s, January);
            await OpenAsync(app, refreshed, January);
            await SwitchBindingAsync(s, on: false);
            using (var off = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
            {
                await OpenAsync(off, refreshed, February);
            }

            await SwitchBindingAsync(s, on: true);
            await SetLimitAsync(s, s.RowKeys[0], 99m);
            var added = await AddPermitRowAsync(s, "S4", 5m);

            using var person = await SignInAsync(app, s);
            using (var refresh = await person.PostAsync(
                       new Uri($"/api/v1/documents/{refreshed.DocumentId}/permit-bindings/{s.Binding}/refresh?periodKey={February}", UriKind.Relative), null))
            {
                Assert.True(refresh.IsSuccessStatusCode, await refresh.Content.ReadAsStringAsync());
            }

            var february = await OpenedAsync(app, person, s, February);
            output.WriteLine($"opened:    January [{Text(await PageAsync(person, s, January))}] February [{Text(february)}] stored [{Text(await StoredAsync(s, February))}]");
            output.WriteLine($"refreshed: January [{Text(await PageAsync(person, refreshed, January))}] February [{Text(await PageAsync(person, refreshed, February))}] stored [{Text(await StoredAsync(refreshed, February))}]");

            Assert.Equal(s.RowKeys.Append(added).Order(), await RowsAsync(s, February));
            Assert.Equal(await PageAsync(person, refreshed, February), february);
            Assert.Equal(await StoredAsync(refreshed, February), await StoredAsync(s, February));
            Assert.Equal([Row(s, 0, 12.5m), Row(s, 1, 3m), Row(s, 2, 7.25m)], await PageAsync(person, s, January));
            if (!year)
            {
                Assert.Contains(Row(s, 0, 99m), february);
            }
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>
    /// A row of the permit was deleted in January. The sheet has one set of rows for the year, so February opens without it, as a refresh
    /// of an open month does not bring it back.
    /// </summary>
    [Fact]
    public async Task A_row_deleted_in_January_does_not_come_back_in_February()
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            await using (var db = Context())
            {
                Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                    $"""
                    UPDATE r SET IsDeleted = 1 FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                    WHERE i.DocumentId = {s.DocumentId} AND r.PeriodKey = {January} AND r.RowKey = {s.RowKeys[1]}
                    """));
            }

            using var person = await SignInAsync(app, s);
            var february = await OpenedAsync(app, person, s, February);
            Assert.Equal([Row(s, 0, 12.5m), Row(s, 2, 7.25m)], february);
            Assert.Equal(february, await PageAsync(person, s, January));
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>Two people open February at once: both get the page, the rows are there once.</summary>
    [Fact]
    public async Task Two_people_open_February_at_once()
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            using var app = Slow();
            await OpenAsync(app, s, January);
            using var first = await SignInAsync(app, s);
            using var second = await SignInAsync(app, s);

            var pages = await Task.WhenAll(OpenedAsync(app, first, s, February), OpenedAsync(app, second, s, February));

            Assert.Equal([Row(s, 0, 12.5m), Row(s, 1, 3m), Row(s, 2, 7.25m)], pages[0]);
            Assert.Equal(pages[0], pages[1]);
            Assert.Equal(s.RowKeys.Order(), await RowsAsync(s, February));
            await using var db = Context();
            Assert.Equal(1, await db.TableInstances.CountAsync(i => i.DocumentId == s.DocumentId && i.PeriodKeyValue == February));
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>The sheet has a copy: the copy gets no rows of the permit, the original gets them once.</summary>
    [Fact]
    public async Task February_of_a_sheet_with_a_copy_opens()
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            await using var db = Context();
            db.DocumentSheets.Add((await db.DocumentSheets.SingleAsync(d => d.DocumentId == s.DocumentId)).CreateCopy(2));
            await db.SaveChangesAsync();
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            using var person = await SignInAsync(app, s);

            Assert.Equal([Row(s, 0, 12.5m), Row(s, 1, 3m), Row(s, 2, 7.25m)], await OpenedAsync(app, person, s, February));
            Assert.Equal(1, await db.TableInstances.CountAsync(
                i => i.DocumentId == s.DocumentId && i.PeriodKeyValue == February && i.SheetCopyId != null));
            Assert.Equal(0, await db.TableRows.CountAsync(r => r.PeriodKeyValue == February && db.TableInstances.Any(
                i => i.Id == r.TableInstanceId && i.DocumentId == s.DocumentId && i.SheetCopyId != null)));
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>
    /// A person typed values in January: a shared one and the one of February's column. February opens later: both are still there, and the
    /// limit an administrator corrected by hand is not replaced by the limit of the permit.
    /// </summary>
    [Fact]
    public async Task Typed_values_stay_when_February_opens()
    {
        var s = await ArrangeAsync(year: true);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            await TypeAsync(s, s.RowKeys[0], s.Doc.ColumnDefIds[2], 41m);
            await TypeAsync(s, s.RowKeys[1], s.Doc.ColumnDefIds[1], 77m);
            using var person = await SignInAsync(app, s);
            var before = await PageAsync(person, s, January, s.Doc.ColumnDefIds[2]);

            await OpenedAsync(app, person, s, February);

            Assert.Contains($"{s.RowKeys[0]}=41", before);
            Assert.Equal(before, await PageAsync(person, s, January, s.Doc.ColumnDefIds[2]));
            Assert.Equal(before, await PageAsync(person, s, February, s.Doc.ColumnDefIds[2]));
            Assert.Equal([Row(s, 0, 12.5m), Row(s, 1, 77m), Row(s, 2, 7.25m)], await PageAsync(person, s, February));
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    /// <summary>
    /// January is approved, then the permit gives another limit and note, then February opens: January stays as it was approved, on its page
    /// and in the tables - also in February's own column, which every month of the sheet shows.
    /// </summary>
    /// <param name="ownColumn">The note of the permit goes to the column of February; otherwise to a shared one.</param>
    /// <param name="approved">January is approved; otherwise it is a control: the note of the permit appears.</param>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task An_approved_January_does_not_change_when_February_opens(bool ownColumn, bool approved)
    {
        var s = await ArrangeAsync(year: true, noteToFebruary: ownColumn);
        await using var _ = s.H;
        try
        {
            using var app = FailFirstEnqueue.StoppedQueueHost(sql, plan: null);
            await OpenAsync(app, s, January);
            if (approved)
            {
                await ApprovedMonths.ApproveAsync(sql, s.DocumentId, s.Doc.SheetDefId, new PeriodKey(January));
            }

            await SetLimitAsync(s, s.RowKeys[0], 99m);
            using var person = await SignInAsync(app, s);
            var limits = await PageAsync(person, s, January);
            var notes = await PageAsync(person, s, January, s.NoteColumnId);
            var stored = await StoredAsync(s, January);

            var february = await OpenedAsync(app, person, s, February);

            Assert.Equal(limits, february);
            Assert.Equal(limits, await PageAsync(person, s, January));
            Assert.Equal(stored, await StoredAsync(s, January));
            var after = await PageAsync(person, s, January, s.NoteColumnId);
            Assert.True(
                approved ? notes.SequenceEqual(after) : after.Contains($"{s.RowKeys[0]}=note 1"),
                $"January ({(approved ? "approved" : "open")}) showed the notes [{Text(notes)}]; after February was opened it shows [{Text(after)}].");
        }
        finally
        {
            await ResetAsync(s);
        }
    }

    // -- helpers ----------------------------------------------------------

    private sealed record Scenario(
        TestDocument Doc, PermitBindingHarness H, string Type, string Binding, long PermitId, List<string> RowKeys, int NoteColumnId,
        long DocumentId, List<long> Others, string UserName);

    private static string Row(Scenario s, int index, decimal limit)
        => $"{s.RowKeys[index]}={limit.ToString("0.###", CultureInfo.InvariantCulture)}";

    private static string Text(IEnumerable<string> rows) => string.Join(", ", rows);

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    /// <summary>Opens the month as a person does and returns what its page shows: the rows with their limits.</summary>
    private async Task<List<string>> OpenedAsync(EcrApiFactory app, HttpClient person, Scenario s, int period)
    {
        using var response = await person.GetAsync(new Uri($"/api/v1/documents/{s.DocumentId}/tables?periodKey={period}", UriKind.Relative));
        var answer = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"The person opens {period}: {(int)response.StatusCode} {answer}. The month has the rows [{Text(await RowsAsync(s, period))}].\n{app.ErrorsText}");
        return await PageAsync(person, s, period);
    }

    private static async Task OpenAsync(EcrApiFactory app, Scenario s, int period)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRowStore>()
            .EnsureTableInstancesAsync(s.DocumentId, new PeriodKey(period), CancellationToken.None);
    }

    /// <summary>The rows of the page in their order, each with what it shows in one column (the limit if none is named).</summary>
    private async Task<List<string>> PageAsync(HttpClient person, Scenario s, int period, int? columnId = null)
    {
        await using var db = Context();
        var instance = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == s.DocumentId && i.PeriodKeyValue == period && i.SheetCopyId == null).Select(i => i.Id).SingleAsync();
        var id = columnId ?? s.Doc.ColumnDefIds[1];
        var code = await db.ColumnDefs.Where(c => c.Id == id).Select(c => c.Code).SingleAsync();
        using var json = JsonDocument.Parse(await person.GetStringAsync(new Uri($"/api/v1/documents/{s.DocumentId}/tables/{instance}", UriKind.Relative)));
        return [.. json.RootElement.GetProperty("rows").EnumerateArray().Select(r =>
        {
            var value = r.GetProperty("cells").TryGetProperty(code, out var cell) ? cell.ToString() : "";
            var shown = decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                ? number.ToString("0.###", CultureInfo.InvariantCulture)
                : value;
            return $"{r.GetProperty("rowKey").GetString()}={shown}";
        })];
    }

    private async Task<List<string>> RowsAsync(Scenario s, int period)
    {
        await using var db = Context();
        return [.. (await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == period && !r.IsDeleted && db.TableInstances.Any(
                i => i.Id == r.TableInstanceId && i.PeriodKeyValue == period && i.DocumentId == s.DocumentId && i.SheetCopyId == null))
            .Select(r => r.RowKeyValue).ToListAsync()).Order()];
    }

    /// <summary>The cells the month itself keeps in the tables, whether its page shows them or not.</summary>
    private async Task<List<string>> StoredAsync(Scenario s, int period)
    {
        await using var db = Context();
        var cells = await (
                from c in db.CellValues.AsNoTracking()
                where c.PeriodKeyValue == period
                join r in db.TableRows.AsNoTracking() on new { P = c.PeriodKeyValue, I = c.TableRowId } equals new { P = r.PeriodKeyValue, I = r.Id }
                where db.TableInstances.Any(i => i.Id == r.TableInstanceId && i.PeriodKeyValue == period && i.DocumentId == s.DocumentId)
                select new { r.RowKeyValue, c.ColumnDefId, c.ValueNumeric, c.ValueString })
            .ToListAsync();
        return [.. cells
            .Select(c => $"{c.RowKeyValue}.{c.ColumnDefId}={c.ValueNumeric?.ToString("0.###", CultureInfo.InvariantCulture) ?? c.ValueString}")
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Stores a value the way a person's edit leaves it: the cell of January and its journal.</summary>
    private async Task TypeAsync(Scenario s, string rowKey, int columnId, decimal value)
    {
        await using var db = Context();
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == January && r.RowKeyValue == rowKey && db.TableInstances.Any(
                i => i.Id == r.TableInstanceId && i.PeriodKeyValue == January && i.DocumentId == s.DocumentId))
            .Select(r => new { r.Id, r.TableInstanceId }).SingleAsync();
        var address = new CellAddress(new PeriodKey(January), row.Id, columnId);
        var data = new CellValueData { ValueNumeric = value };
        await new NormalizedCellStore(db).ApplyAsync(
            new CellChangeSet(row.TableInstanceId, [new CellRecord(address, s.Doc.TableDefId, data)], [], [row.Id], 1, IsLateEdit: false), default);
        await new AuditWriter(db).WriteCellChangesAsync(
            [new CellChangeRecord(DateTime.UtcNow, address, s.DocumentId, rowKey, null, value.ToString(CultureInfo.InvariantCulture), 1, CellChangeOrigins.UserEdit, false, null)], default);
    }

    private async Task SwitchBindingAsync(Scenario s, bool on)
    {
        await using var db = Context();
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.PermitSheetBinding SET IsActive = {on} WHERE SheetTableDefId = {s.Doc.TableDefId}"));
    }

    private async Task SetLimitAsync(Scenario s, string rowKey, decimal limit)
    {
        await using var db = Context();
        var entry = long.Parse(rowKey[1..], CultureInfo.InvariantCulture);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"UPDATE dic.RegistryValue SET ValueNumeric = {limit} WHERE RegistryEntryId = {entry} AND ValueNumeric IS NOT NULL"));
    }

    /// <summary>One more row in the same permit; returns its key.</summary>
    private static async Task<string> AddPermitRowAsync(Scenario s, string substance, decimal limit)
    {
        var type = (await s.H.Types.Permits.FindByCodeAsync(s.Type, default))!;
        var table = (await s.H.Types.Permits.ListTablesAsync(type.Id, default)).Single(t => t.Code == "Emissions");
        var rows = (await s.H.Types.Registries.FindDefinitionByIdAsync(table.RegistryDefId, default))!;
        var row = new RegistryEntry(rows.Id, EcrCode.Create($"{s.Binding}_{substance}"), PermitHarness.Text(substance), 1, DateTime.UnixEpoch);
        row.SetOrdinal(1000);
        s.H.Db.RegistryEntries.Add(row);
        await s.H.Db.SaveChangesAsync();
        Add("PERMIT", CellDataType.Lookup, s.PermitId);
        Add("Substance", CellDataType.String, substance);
        Add("Limit", CellDataType.Decimal, limit);
        await s.H.Db.SaveChangesAsync();
        return $"P{row.Id}";

        void Add(string field, CellDataType kind, object value)
        {
            var stored = new RegistryValue(row.Id, rows.Fields.Single(f => f.Code == field).Id);
            stored.Set(kind, value, null);
            s.H.Db.RegistryValues.Add(stored);
        }
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, Scenario s)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName = s.UserName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>Documents nobody has opened yet, with the rows of one permit; January to March are open.</summary>
    private async Task<Scenario> ArrangeAsync(bool year, int documents = 1, int permitRows = 3, bool noteToFebruary = false)
    {
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var type = $"AIR{tag}";
        var sheet = await PermitBindingHarness.PrepareSheetAsync(sql, withDocument: false);
        var h = await PermitBindingHarness.CreateAsync(sql, PermitBindingHarness.Everything);
        await h.PublishEmissionsTypeAsync(type);
        (string, decimal, string?)[] emissions = permitRows == 3
            ? [("S1", 12.5m, "note 1"), ("S2", 3m, null), ("S3", 7.25m, null)]
            : [.. Enumerable.Range(1, permitRows).Select(i => ($"S{i:D3}", (decimal)i, i % 2 == 1 ? $"note {i}" : null))];
        var permit = await h.SeedPermitAsync(type, $"N1{tag}", "Site A", new DateOnly(2026, 1, 1), null, true, emissions);

        await using var db = Context();
        var noteColumn = sheet.NoteColumnId;
        if (year)
        {
            await db.TableDefs.Where(t => t.Id == sheet.Doc.TableDefId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutKind, TableLayoutKind.MonthsInColumns));
            var own = new ColumnDef(sheet.Doc.TableDefId, EcrCode.Create($"M2_{tag}"), PermitHarness.Text("M2"), 12, CellDataType.String);
            own.SetMonth(true, 2);
            own.SetReadOnly(true);
            db.ColumnDefs.Add(own);
            await db.SaveChangesAsync();
            noteColumn = noteToFebruary ? own.Id : noteColumn;
        }

        await using (var save = await h.NextRequestAsync())
        {
            await save.Save.HandleAsync(
                sheet.Doc.TemplateVersionId, $"B{tag}",
                new SavePermitBindingRequest(
                    sheet.Doc.TableDefId, type, "Emissions", "Rows", "ByFacilityPeriodEnd", null, true,
                    [
                        new PermitBindingColumnRequest("RowKey", "Substance", sheet.Doc.ColumnDefIds[0]),
                        new PermitBindingColumnRequest("Limit", "Limit", sheet.Doc.ColumnDefIds[1]),
                        new PermitBindingColumnRequest("Info", "Note", noteColumn),
                    ]),
                CancellationToken.None);
        }

        var version = await db.TemplateVersions.SingleAsync(v => v.Id == sheet.Doc.TemplateVersionId);
        if (year)
        {
            version.SetLayout(TemplateLayout.YearWithMonthColumns);
        }

        version.Publish(1, Before);
        var project = new Project(
            EcrCode.Create($"PRJ{tag}"), PermitHarness.Text("Project"), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            version.Id, PeriodKind.Monthly, await db.PeriodPolicies.Select(p => p.Id).FirstAsync(), "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        project.Activate(Before);
        var now = DateTime.UtcNow;
        for (var month = 1; month <= 3; month++)
        {
            var period = new Period(
                project.Id, new PeriodKey(202600 + month), (byte)month,
                new DateOnly(2026, month, 1), new DateOnly(2026, month, DateTime.DaysInMonth(2026, month)));
            period.AdvanceTo(PeriodState.Closed, Before);
            period.Reopen(now.AddDays(1), "correction", now);
            db.Periods.Add(period);
        }

        var ids = new List<long>();
        for (var i = 0; i < documents; i++)
        {
            var document = new Document(project.Id, $"DOC{tag}{i}", 1, Before);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            db.DocumentSheets.Add(new DocumentSheet(document.Id, sheet.Doc.SheetDefId));
            await db.SaveChangesAsync();
            await new DocumentHeaderStore(db).SaveValuesAsync(
                document.Id,
                new Dictionary<int, DocumentHeaderValueData> { [sheet.FacilityHeaderId] = new() { ValueString = "Site A" } },
                CancellationToken.None);
            ids.Add(document.Id);
        }

        await db.Database.ExecuteSqlAsync($"UPDATE doc.Project SET WindowOffsetDays = {Project.MaxWindowOffsetDays} WHERE Id = {project.Id}");
        return new Scenario(
            sheet.Doc, h, type, $"B{tag}", permit.EntryId, [.. permit.RowEntryIds.Select(id => $"P{id}")], noteColumn,
            ids[0], [.. ids.Skip(1)], await NewUserAsync(db, project.Id));
    }

    private static async Task<string> NewUserAsync(EcrDbContext db, int projectId)
    {
        var name = $"omp_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), PermitHarness.Text("Editor"));
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        db.RolePermissions.AddRange(new RolePermission(role.Id, "Document.View"), new RolePermission(role.Id, "Registry.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync();
        return name;
    }

    private async Task ResetAsync(Scenario s)
    {
        await using var db = Context();
        await YearLayoutCleanup.ResetAsync(db, [s.Doc.TemplateVersionId]);
    }

    /// <summary>The application whose openings of February are slow to commit, so that two of them run into each other.</summary>
    private EcrApiFactory Slow() => new(sql)
    {
        ExtraServices = services => services.ConfigureDbContext<EcrDbContext>(options => options.AddInterceptors(new SlowCommit())),
    };

    private sealed class SlowCommit : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<TableInstance>().Any(e => e.Entity.PeriodKeyValue == February) == true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }
}
