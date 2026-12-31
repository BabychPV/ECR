// tests/Ecr.Api.Tests/MonthColumnRoutedWriteApiTests.NoChangeRows.cs
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A cell that is kept in another month and does not change: no row is claimed or touched for it, neither in the opened month nor in the month that keeps
/// it, so nobody is told that the sheet was updated.
/// </summary>
public sealed partial class MonthColumnRoutedWriteApiTests
{
    private const string NoChange = "coord-b25-other-month-noop";

    /// <summary>One cell as the page sends it.</summary>
    private sealed record Put(string Alias, string? Value, bool Blank = false);

    /// <summary>Whether the commands of this flow are counted; the jobs of the application run in flows of their own.</summary>
    private static readonly AsyncLocal<StrongBox<bool>?> Counted = new();

    /// <summary>The same number again: other templates (number of columns), months in both directions, the month that keeps a column of the year.</summary>
    /// <remarks>Mutation: claim all rows of the request in <c>RouteForeignOwnersAsync</c>, or touch the rows of all cells of the owner - red.</remarks>
    [Theory]
    [InlineData(Oct, "M11", 202611, 2)]
    [InlineData(Oct, "PLAIN", 202601, 2)]
    [InlineData(202603, "M1", 202601, 4)]
    [InlineData(202611, "M10", Oct, 5)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task An_unchanged_cell_of_another_month_touches_no_row_and_tells_nobody(int view, string alias, int owner, int columnCount)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 3, 10, 11], columnCount: columnCount).ConfigureAwait(true);
        using var app = Routed();
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        using var other = await EnterAsync(app, await ColleagueAsync(s).ConfigureAwait(true)).ConfigureAwait(true);
        await SavedAsync(app, me, s, view, new Put(alias, "5")).ConfigureAwait(true);
        var before = (await RowVersionAsync(s, view).ConfigureAwait(true), await RowVersionAsync(s, owner).ConfigureAwait(true));
        var marker = await MarkerAsync(app, other, s, view).ConfigureAwait(true);

        var (answer, sent) = await SavedAsync(app, me, s, view, new Put(alias, "5")).ConfigureAwait(true);

        Assert.Equal(before, (await RowVersionAsync(s, view).ConfigureAwait(true), await RowVersionAsync(s, owner).ConfigureAwait(true)));
        Assert.Equal(sent, answer.GetProperty("rowVersions").GetProperty(s.RowKey).GetString());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("recalculationJobId").ValueKind);
        Assert.False((await ChangesAsync(app, other, s, view, marker).ConfigureAwait(true)).GetProperty("changed").GetBoolean());
        Assert.Equal([(owner, 5m)], await StoredAsync(s, alias).ConfigureAwait(true));
        Assert.Equal([owner], await AuditPeriodsAsync(s, alias).ConfigureAwait(true));
    }

    /// <summary>
    /// Values no journal knows of, kept in two other months, are saved again at once: only the save itself could be told of, and it has no name. A real change
    /// beside them leaves the rows of the months it does not touch alone, and the page of every month names the person.
    /// </summary>
    /// <remarks>Mutation: touch the rows of the owners without a look at what they hold - the version of November and the message without a name are red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task Unchanged_cells_of_two_other_months_tell_nobody_and_a_real_change_names_the_person()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        await HoldAsync(s, 202611, "M11", 7m).ConfigureAwait(true);
        await HoldAsync(s, 202601, "PLAIN", 5m).ConfigureAwait(true);
        using var app = Routed();
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        using var other = await EnterAsync(app, await ColleagueAsync(s).ConfigureAwait(true)).ConfigureAwait(true);
        int[] months = [202601, Oct, 202611];
        var before = await VersionsAsync().ConfigureAwait(true);
        var markers = new Dictionary<int, string>();
        foreach (var month in months)
        {
            markers[month] = await MarkerAsync(app, other, s, month).ConfigureAwait(true);
        }

        await SavedAsync(app, me, s, Oct, new Put("M11", "7"), new Put("PLAIN", "5")).ConfigureAwait(true);

        Assert.Equal(before, await VersionsAsync().ConfigureAwait(true));
        Assert.Empty(await AuditPeriodsAsync(s, "M11").ConfigureAwait(true));
        foreach (var month in months)
        {
            var told = await ChangesAsync(app, other, s, month, markers[month]).ConfigureAwait(true);
            Assert.False(told.GetProperty("changed").GetBoolean(), $"{month}: {told}");
        }

        await SavedAsync(app, me, s, Oct, new Put("M10", "3"), new Put("M11", "7")).ConfigureAwait(true);

        var after = await VersionsAsync().ConfigureAwait(true);
        Assert.Equal((before[0], before[2]), (after[0], after[2]));
        Assert.NotEqual(before[1], after[1]);
        foreach (var month in months)
        {
            var told = await ChangesAsync(app, other, s, month, markers[month]).ConfigureAwait(true);
            Assert.True(told.GetProperty("changed").GetBoolean(), $"{month}: {told}");
            Assert.Equal(s.UserName, told.GetProperty("lastChangedBy").GetString());
        }

        async Task<string[]> VersionsAsync()
        {
            var versions = new List<string>();
            foreach (var month in months)
            {
                versions.Add(await RowVersionAsync(s, month).ConfigureAwait(false));
            }

            return [.. versions];
        }
    }

    /// <summary>A clearing of a cell that is empty in its month, with and without a row there, changes nothing either.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task A_clearing_of_an_empty_cell_of_another_month_touches_no_row(bool ownerHasRow)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11], dropRowIn: ownerHasRow ? [] : [202611]).ConfigureAwait(true);
        using var app = Routed();
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        var before = await RowVersionAsync(s, Oct).ConfigureAwait(true);

        var (answer, sent) = await SavedAsync(app, me, s, Oct, new Put("M11", null)).ConfigureAwait(true);

        Assert.Equal(before, await RowVersionAsync(s, Oct).ConfigureAwait(true));
        Assert.Equal(sent, answer.GetProperty("rowVersions").GetProperty(s.RowKey).GetString());
        Assert.Empty(await StoredAsync(s, "M11").ConfigureAwait(true));
    }

    /// <summary>
    /// Beside a cell that changes - of the opened month or of a third one - the row of the unchanged one is left alone. The change is told with its author.
    /// </summary>
    [Theory]
    [InlineData("M10", Oct)]
    [InlineData("M12", 202612)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task Beside_a_change_only_the_row_that_changes_is_touched(string changed, int owner)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11, 12]).ConfigureAwait(true);
        using var app = Routed();
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        using var other = await EnterAsync(app, await ColleagueAsync(s).ConfigureAwait(true)).ConfigureAwait(true);
        await SavedAsync(app, me, s, Oct, new Put("M11", "5")).ConfigureAwait(true);
        var november = await RowVersionAsync(s, 202611).ConfigureAwait(true);
        var written = await RowVersionAsync(s, owner).ConfigureAwait(true);
        var marker = await MarkerAsync(app, other, s, Oct).ConfigureAwait(true);
        var november0 = await MarkerAsync(app, other, s, 202611).ConfigureAwait(true);

        var (answer, sent) = await SavedAsync(app, me, s, Oct, new Put("M11", "5"), new Put(changed, "8")).ConfigureAwait(true);

        Assert.Equal(november, await RowVersionAsync(s, 202611).ConfigureAwait(true));
        Assert.NotEqual(written, await RowVersionAsync(s, owner).ConfigureAwait(true));
        Assert.NotEqual(sent, answer.GetProperty("rowVersions").GetProperty(s.RowKey).GetString());
        Assert.Equal(await RowVersionAsync(s, Oct).ConfigureAwait(true), answer.GetProperty("rowVersions").GetProperty(s.RowKey).GetString());
        Assert.Equal([(owner, 8m)], await StoredAsync(s, changed).ConfigureAwait(true));
        Assert.Equal([202611], await AuditPeriodsAsync(s, "M11").ConfigureAwait(true));

        // Both pages are told who it was, never "somebody".
        foreach (var (period, since) in new[] { (Oct, marker), (202611, november0) })
        {
            var told = await ChangesAsync(app, other, s, period, since).ConfigureAwait(true);
            Assert.True(!told.GetProperty("changed").GetBoolean() || told.GetProperty("lastChangedBy").GetString() == s.UserName, $"{period}: {told}");
        }
    }

    /// <summary>An explicit blank where nothing was is a change; the same blank again is none.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task An_explicit_blank_of_another_month_is_a_change_once()
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        using var app = Routed();
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        var empty = await RowVersionAsync(s, 202611).ConfigureAwait(true);

        await SavedAsync(app, me, s, Oct, new Put("M11", null, Blank: true)).ConfigureAwait(true);
        var blank = await RowVersionAsync(s, 202611).ConfigureAwait(true);
        await SavedAsync(app, me, s, Oct, new Put("M11", null, Blank: true)).ConfigureAwait(true);

        Assert.NotEqual(empty, blank);
        Assert.Equal(blank, await RowVersionAsync(s, 202611).ConfigureAwait(true));
    }

    /// <summary>
    /// Another person enters 42 in that very cell from the month that keeps it. Before the save has read the month: the save is refused with both values.
    /// After it: the save writes nothing, 42 stays, and the next edit is refused, for this person has not seen 42.
    /// </summary>
    /// <param name="stored">The value before; <c>null</c> - none.</param>
    /// <param name="afterTheRead">The other save falls between the reading of the month and the write.</param>
    [Theory]
    [InlineData("5", false)]
    [InlineData(null, false)]
    [InlineData("5", true)]
    [InlineData(null, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task What_another_person_enters_meanwhile_in_the_month_of_the_cell_stays(string? stored, bool afterTheRead)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11]).ConfigureAwait(true);
        var before = new BeforeTheWrite();
        var after = new AfterTheRead(202611);
        using var app = Routed(services =>
        {
            services.ConfigureDbContext<EcrDbContext>(o => o.AddInterceptors(before));
            after.Watch(services);
        });
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(true);
        using var other = await EnterAsync(app, await ColleagueAsync(s).ConfigureAwait(true)).ConfigureAwait(true);
        if (stored is not null)
        {
            await SavedAsync(app, me, s, Oct, new Put("M11", stored)).ConfigureAwait(true);
        }

        var seen = await RowAsync(me, s, Oct).ConfigureAwait(true);
        Task Theirs() => SavedAsync(app, other, s, 202611, new Put("M11", "42"));
        if (afterTheRead)
        {
            after.Arm(Theirs);
        }
        else
        {
            before.Arm(Theirs);
        }

        var (status, body) = await SendAsync(me, s, Oct, seen, new Put("M11", stored)).ConfigureAwait(true);

        Assert.True(afterTheRead ? after.Done : before.Done);
        Assert.True(status == (afterTheRead ? HttpStatusCode.OK : HttpStatusCode.Conflict), $"{status}: {body}\n{app.ErrorsText}");
        Assert.Equal([(202611, 42m)], await StoredAsync(s, "M11").ConfigureAwait(true));
        var (next, text) = await SendAsync(me, s, Oct, seen, new Put("M11", "6")).ConfigureAwait(true);
        Assert.True(next == HttpStatusCode.Conflict, $"The next edit: {next}: {text}");
    }

    /// <summary>A save without a change asks the database the same number of times for one cell and for a thousand, and never more than one that writes.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", NoChange)]
    public async Task The_number_of_commands_does_not_grow_with_the_unchanged_cells()
    {
        var one = await CommandsAsync(rows: 1).ConfigureAwait(true);
        var many = await CommandsAsync(rows: 1000).ConfigureAwait(true);

        Assert.True(one.Same.Count == many.Same.Count, $"1 cell: {one.Same.Count}, 1000 cells: {many.Same.Count}\n{string.Join("\n---\n", many.Same)}");
        Assert.True(one.Same.Count < one.Changed.Count, $"unchanged {one.Same.Count}, changed {one.Changed.Count}");
        Assert.DoesNotContain(many.Same, c => c.Contains("UPDATE", StringComparison.Ordinal) && c.Contains("doc.TableRow", StringComparison.Ordinal));
    }

    private async Task<(List<string> Changed, List<string> Same)> CommandsAsync(int rows)
    {
        var s = await ArrangeAsync(instanceMonths: [1, 10, 11], rowCount: rows).ConfigureAwait(false);
        // Neither the session nor the draft template is read again on the clock of the machine while the saves are counted.
        using var app = Routed(lasting: true);
        app.Server.PreserveExecutionContext = true;
        using var me = await EnterAsync(app, s.UserName).ConfigureAwait(false);
        var texts = new ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            // The setting of the server is read again every ten minutes, whatever is measured.
            if (Counted.Value is not { Value: true } || command.CommandText == StaleMapQueryHintInterceptor.ServerDopSql)
            {
                return false;
            }

            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        });

        async Task<List<string>> SaveAllAsync(string value)
        {
            var slice = (await GetSliceAsync(me, s, Oct).ConfigureAwait(false)).GetProperty("rows").EnumerateArray().ToList();
            Assert.Equal(rows, slice.Count);
            var flag = new StrongBox<bool>(true);
            Counted.Value = flag;
            texts.Clear();
            var (status, body) = await SendAsync(me, s, Oct, slice, new Put("M11", value)).ConfigureAwait(false);
            flag.Value = false;
            Counted.Value = null;
            Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
            Assert.NotEmpty(texts);
            return [.. texts];
        }

        // The first save also fills the caches.
        await SaveAllAsync("1").ConfigureAwait(false);
        var changed = await SaveAllAsync("5").ConfigureAwait(false);
        return (changed, await SaveAllAsync("5").ConfigureAwait(false));
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>A stored value that no journal knows of.</summary>
    private static async Task HoldAsync(Scenario s, int period, string alias, decimal value)
    {
        await using var db = s.Builder.CreateContext();
        db.CellValues.Add(new CellValue(
            new CellAddress(new PeriodKey(period), s.Others[period].RowIds[0], s.ColumnIds[alias]), s.Doc.TableDefId, new CellValueData { ValueNumeric = value }));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private EcrApiFactory Routed(Action<IServiceCollection>? services = null, bool lasting = false)
        => new(sql, stampCacheSeconds: lasting ? 300 : 0, revisionWindow: lasting ? TimeSpan.FromMinutes(5) : null)
        {
            Settings = new Dictionary<string, string> { ["Collection:MonthColumnRouting"] = "true" },
            ExtraServices = services,
        };

    private static async Task<HttpClient> EnterAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"login: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>A second person with the role of the first.</summary>
    private static async Task<string> ColleagueAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        var name = $"q17c_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RoleAssignments.Add(new RoleAssignment(role, user.Id, null));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private static async Task<JsonElement> RowAsync(HttpClient client, Scenario s, int period)
        => (await GetSliceAsync(client, s, period).ConfigureAwait(false)).GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("rowKey").GetString() == s.RowKey);

    private static async Task<(JsonElement Answer, string Sent)> SavedAsync(
        EcrApiFactory app, HttpClient client, Scenario s, int period, params Put[] cells)
    {
        var row = await RowAsync(client, s, period).ConfigureAwait(false);
        var (status, body) = await SendAsync(client, s, period, row, cells).ConfigureAwait(false);
        Assert.True(status == HttpStatusCode.OK, $"{status}: {body}\n{app.ErrorsText}");
        return (JsonDocument.Parse(body).RootElement.Clone(), row.GetProperty("rowVersion").GetString()!);
    }

    private static Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpClient client, Scenario s, int period, JsonElement row, params Put[] cells)
        => SendAsync(client, s, period, [row], cells);

    /// <summary>The cells in every given row, with the version and the values the slice has shown.</summary>
    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpClient client, Scenario s, int period, IReadOnlyList<JsonElement> rows, params Put[] cells)
    {
        using var response = await client.PatchAsJsonAsync(new Uri($"/api/v1/documents/{Num(s.Doc.DocumentId)}/cells", UriKind.Relative), new
        {
            tableInstanceId = InstanceOf(s, period),
            periodKey = period,
            origin = "UserEdit",
            rows = rows.Select(row => new
            {
                rowKey = row.GetProperty("rowKey").GetString(),
                baseVersion = row.GetProperty("rowVersion").GetString(),
                cells = cells.Select(c => new
                {
                    columnCode = s.ColumnCodes[c.Alias],
                    value = c.Value,
                    isEmpty = c.Blank,
                    expected = SeenCell.Of(row, s.ColumnCodes[c.Alias]),
                }),
            }),
        }).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<string> MarkerAsync(EcrApiFactory app, HttpClient client, Scenario s, int period)
        => (await ChangesAsync(app, client, s, period, since: null).ConfigureAwait(false)).GetProperty("marker").GetString()!;

    private static async Task<JsonElement> ChangesAsync(EcrApiFactory app, HttpClient client, Scenario s, int period, string? since)
    {
        var tail = since is null ? string.Empty : $"&since={Uri.EscapeDataString(since)}";
        using var response = await client.GetAsync(new Uri(
            $"/api/v1/documents/{Num(s.Doc.DocumentId)}/sheets/{Num(s.Doc.SheetDefId)}/changes?periodKey={Num(period)}{tail}", UriKind.Relative))
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}\n{app.ErrorsText}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Lets another person save right after a save has read the cells of the month that keeps them.</summary>
    private sealed class AfterTheRead(int period)
    {
        private Func<Task>? _other;

        /// <summary>The other person has saved.</summary>
        public bool Done { get; private set; }

        /// <summary>The other person saves after the next such read.</summary>
        public void Arm(Func<Task> other) => _other = other;

        /// <summary>Puts a watcher in front of the store of cells.</summary>
        public void Watch(IServiceCollection services)
        {
            var real = services.Last(d => d.ServiceType == typeof(ICellStore)).ImplementationFactory!;
            services.AddScoped(sp =>
            {
                var watched = DispatchProxy.Create<ICellStore, Watcher>();
                ((Watcher)(object)watched).Set((ICellStore)real(sp), this);
                return watched;
            });
        }

        private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ThenAsync(
            Task<IReadOnlyDictionary<CellAddress, CellValueData>> read, IReadOnlyCollection<CellAddress> cells)
        {
            var values = await read.ConfigureAwait(false);
            if (cells.Count > 0 && cells.All(c => c.PeriodKey.Value == period) && Interlocked.Exchange(ref _other, null) is { } other)
            {
                await other().ConfigureAwait(false);
                Done = true;
            }

            return values;
        }

        /// <summary>Passes every call on.</summary>
#pragma warning disable CA1852 // DispatchProxy makes a subclass of it at run time
        public class Watcher : DispatchProxy
#pragma warning restore CA1852
        {
            private ICellStore? _real;
            private AfterTheRead? _watch;

            internal void Set(ICellStore real, object watch) => (_real, _watch) = (real, (AfterTheRead)watch);

            /// <inheritdoc />
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                try
                {
                    var result = targetMethod!.Invoke(_real, args);
                    return targetMethod.Name == nameof(ICellStore.ReadCellsAsync)
                        ? _watch!.ThenAsync((Task<IReadOnlyDictionary<CellAddress, CellValueData>>)result!, (IReadOnlyCollection<CellAddress>)args![0]!)
                        : result;
                }
                catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
                {
                    ExceptionDispatchInfo.Capture(inner).Throw();
                    throw;
                }
            }
        }
    }
}
