// tests/Ecr.Api.Tests/CellSourceYearLayoutApiTests.cs
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents.CellSources;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// pi-binding-year: the sheet shows the whole year, so in July a person also sees March. The number of March, its mark and its value of PI
/// are kept in March, and everything the page does with the cell has to look there.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage3)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "pi-binding-year")]
public sealed class CellSourceYearLayoutApiTests(SqlServerFixture sql)
{
    private const int Year = 2099;
    private const string Password = "Cell-Source-Year-1!";
    private const decimal OfMarch = 42.5m;
    private const decimal OfJuly = 7.25m;
    private static readonly DateTime Now = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    private sealed record World(
        TestDocumentBuilder Builder, TestDocument Doc, IReadOnlyDictionary<int, long> Instances, string RowKey,
        IReadOnlyDictionary<int, (int Column, string Code, int Binding)> Bound, string User);

    [Fact]
    public async Task July_shows_the_value_of_PI_of_March()
    {
        var w = await ArrangeAsync();
        using var app = Boot(w);
        using var client = await SignInAsync(app, w.User);

        var sources = (await SliceAsync(client, w, 7)).GetProperty("sourceCells");

        Assert.Equal(OfJuly, Number(sources.GetProperty(Cell(w, 7)).GetProperty("piValue")));
        Assert.Equal(OfMarch, Number(sources.GetProperty(Cell(w, 3)).GetProperty("piValue")));
    }

    [Fact]
    public async Task March_is_typed_over_and_returned_to_PI_from_July()
    {
        var w = await ArrangeAsync();
        using var app = Boot(w);
        using var client = await SignInAsync(app, w.User);

        await PatchAsync(app, client, w, value: "100", seen: null, reason: "meter was out of order");
        Assert.Equal((100m, w.Bound[3].Binding), await StoredAsync(w, 3));
        Assert.Equal((null, null), await StoredAsync(w, 7));

        var manual = (await SliceAsync(client, w, 7)).GetProperty("formulaOverride").GetProperty("manualCells").GetProperty(Cell(w, 3));
        Assert.Equal(("Pi", OfMarch), (manual.GetProperty("source").GetString(), Number(manual.GetProperty("piValue"))));

        await PatchAsync(app, client, w, value: null, seen: "100", reason: null);
        Assert.Equal((OfMarch, null), await StoredAsync(w, 3));
        Assert.Equal((null, null), await StoredAsync(w, 7));
    }

    /// <summary>The same number of March with another reason: the number stays, the mark is new, so the rows of both months are claimed and the journal has a line.</summary>
    /// <remarks>Mutation: leave the marks out of the comparison in <c>PatchCellsHandler.RouteForeignOwnersAsync</c> - the second reason is lost.</remarks>
    [Fact]
    [Trait("Requirement", "coord-b25-other-month-noop")]
    public async Task March_typed_again_from_July_with_another_reason_is_a_change()
    {
        var w = await ArrangeAsync();
        using var app = Boot(w);
        using var client = await SignInAsync(app, w.User);
        await PatchAsync(app, client, w, value: "100", seen: null, reason: "first");
        var before = (await RowVersionAsync(w, 3), await RowVersionAsync(w, 7));

        await PatchAsync(app, client, w, value: "100", seen: "100", reason: "again");

        Assert.Equal((100m, w.Bound[3].Binding), await StoredAsync(w, 3));
        Assert.NotEqual(before.Item1, await RowVersionAsync(w, 3));
        Assert.NotEqual(before.Item2, await RowVersionAsync(w, 7));
        await using var db = w.Builder.CreateContext();
        var (document, column) = (w.Doc.DocumentId, w.Bound[3].Column);
        Assert.Equal(["again"], await db.CellFormulaOverrides.AsNoTracking().Where(o => o.ColumnDefId == column).Select(o => o.Reason).ToListAsync());
        Assert.Equal(["first", "again"], await db.Database.SqlQuery<string>(
            $"SELECT Reason AS Value FROM aud.CellChange WHERE DocumentId = {document} AND ColumnDefId = {column} ORDER BY Id").ToListAsync());
    }

    private static async Task<string> RowVersionAsync(World w, int month)
    {
        await using var db = w.Builder.CreateContext();
        var (period, instance) = (Period(month), w.Instances[month]);
        return Convert.ToBase64String(await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == period && r.TableInstanceId == instance).Select(r => r.RowVersion).SingleAsync());
    }

    /// <summary>
    /// The collection writes a new number of March after the return to PI has read the old one and before it takes its locks. The collection
    /// leaves the cell alone, a person still holds it, so nobody but the return can bring the new number into the cell.
    /// </summary>
    /// <remarks>
    /// The order is set by the catalogue of the values: the collection runs to its end inside the first read of the return.
    /// Mutation: take the call of <c>ReconcileSourceRestoresAsync</c> out of <c>PatchCellsHandler.RouteForeignOwnersAsync</c>
    /// (<c>PatchCellsHandler.MonthRouting.cs</c>) - March keeps 42.5, the number the return had read first.
    /// </remarks>
    [Fact]
    public async Task March_returned_to_PI_from_July_takes_the_number_collected_meanwhile()
    {
        var w = await ArrangeAsync();
        var collection = new Meanwhile();
        using var app = Boot(w, collection);
        using var client = await SignInAsync(app, w.User);
        await PatchAsync(app, client, w, value: "100", seen: null, reason: "meter was out of order");

        await PatchAsync(
            app, client, w, value: null, seen: "100", reason: null,
            beforeSend: () => collection.Next = () => CollectMarchAsync(app, w, hours: 3, value: 17m));

        Assert.Equal(1, collection.Ran);
        await using var db = w.Builder.CreateContext();
        var (binding, march) = (w.Bound[3].Binding, w.Instances[3]);
        Assert.Equal(51m, await db.CellSourceValues.Where(v => v.BindingId == binding && v.TableInstanceId == march).Select(v => v.Value).SingleAsync());
        Assert.Equal((51m, null), await StoredAsync(w, 3));
        Assert.Equal((null, null), await StoredAsync(w, 7));
    }

    [Fact]
    public async Task July_tells_where_the_number_of_March_comes_from()
    {
        var w = await ArrangeAsync();
        using var app = Boot(w);
        using var client = await SignInAsync(app, w.User);

        using var response = await client.GetAsync(Uri(
            w, $"tables/{w.Instances[7]}/cell-source?rowKey={w.RowKey}&columnDefId={w.Bound[3].Column}"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
        var binding = JsonDocument.Parse(text).RootElement.GetProperty("binding");

        Assert.True(binding.ValueKind == JsonValueKind.Object, $"July does not say that the cell of March is bound to PI: {text}");
        Assert.Equal(OfMarch, Number(binding.GetProperty("piValue")));
        Assert.Equal("2099-03-01T00:00", binding.GetProperty("localFrom").GetString());
    }

    /// <summary>
    /// A number of the whole year is kept in January; the hint names the month it was read for, and says when a closed January is the reason
    /// that the cell does not show it.
    /// </summary>
    [Theory]
    [InlineData(PeriodState.Open)]
    [InlineData(PeriodState.Closed)]
    public async Task July_tells_which_month_gave_the_number_of_the_year(PeriodState january)
    {
        var w = await ArrangeAsync();
        await using (var db = w.Builder.CreateContext())
        {
            var march = await db.CellSourceBindings.AsNoTracking().SingleAsync(b => b.Id == w.Bound[3].Binding);
            var ofYear = CellSourceBinding.Create(
                march.EntityFieldMapId, w.Doc.TableDefId, w.Doc.ColumnDefIds[1], w.RowKey, AggregationKind.Sum, isStep: false,
                CellWindowSpec.CalendarMonth, allowManualOverride: true, march.CreatedByUserId, Now);
            db.CellSourceBindings.Add(ofYear);
            await db.SaveChangesAsync();
            var from = new DateTime(Year, 3, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(-5);
            db.CellSourceValues.Add(new CellSourceValue(
                ofYear.Id, w.Instances[1], Period(1), 99.5m, 100m, 31, from, from.AddDays(31), from.AddDays(31)));
            var (project, first) = (w.Doc.ProjectId, Period(1));
            (await db.Periods.SingleAsync(p => p.ProjectId == project && p.PeriodKeyValue == first)).AdvanceTo(january, Now);
            await db.SaveChangesAsync();
        }

        using var app = Boot(w);
        using var client = await SignInAsync(app, w.User);
        using var response = await client.GetAsync(Uri(
            w, $"tables/{w.Instances[7]}/cell-source?rowKey={w.RowKey}&columnDefId={w.Doc.ColumnDefIds[1]}"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}\n{app.ErrorsText}");
        var view = JsonDocument.Parse(text).RootElement;
        var binding = view.GetProperty("binding");

        Assert.True(binding.ValueKind == JsonValueKind.Object, $"July does not say that the cell of the year is bound to PI: {text}");
        Assert.Equal(99.5m, Number(binding.GetProperty("piValue")));
        Assert.Equal("2099-03-01T00:00", binding.GetProperty("localFrom").GetString());
        Assert.Equal(Period(3), view.GetProperty("windowPeriodKey").GetInt32());
        var closed = binding.TryGetProperty("closedMonth", out var month) && month.ValueKind == JsonValueKind.Number ? month.GetInt32() : (int?)null;
        Assert.Equal(january == PeriodState.Closed ? Period(1) : (int?)null, closed);
    }

    private static string Cell(World w, int month) => $"{w.RowKey}:{w.Bound[month].Code}";

    /// <summary>Changes the cell of March while July is open.</summary>
    private static async Task PatchAsync(
        EcrApiFactory app, HttpClient client, World w, string? value, string? seen, string? reason, Action? beforeSend = null)
    {
        var version = (await SliceAsync(client, w, 7)).GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("rowKey").GetString() == w.RowKey).GetProperty("rowVersion").GetString();
        beforeSend?.Invoke();
        using var response = await client.PatchAsJsonAsync(Uri(w, "cells"), new
        {
            tableInstanceId = w.Instances[7],
            periodKey = Period(7),
            origin = "UserEdit",
            rows = new[]
            {
                new
                {
                    rowKey = w.RowKey,
                    baseVersion = version,
                    cells = new[] { new { columnCode = w.Bound[3].Code, value, overrideReason = reason, expected = new { value = seen } } },
                },
            },
        });
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"The cell of March could not be changed from July: {response.StatusCode} {await response.Content.ReadAsStringAsync()}\n{app.ErrorsText}");
    }

    /// <summary>The number of March in the instance of a month, and the binding of its mark.</summary>
    private static async Task<(decimal? Value, int? Binding)> StoredAsync(World w, int month)
    {
        await using var db = w.Builder.CreateContext();
        var (period, instance, column) = (Period(month), w.Instances[month], w.Bound[3].Column);
        var row = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == period && r.TableInstanceId == instance).Select(r => r.Id).SingleAsync();
        var value = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == period && c.TableRowId == row && c.ColumnDefId == column)
            .Select(c => c.ValueNumeric).SingleOrDefaultAsync();
        var binding = await db.CellFormulaOverrides.AsNoTracking()
            .Where(o => o.PeriodKeyValue == period && o.TableRowId == row && o.ColumnDefId == column)
            .Select(o => o.BindingId).SingleOrDefaultAsync();
        return (value, binding);
    }

    private static async Task<JsonElement> SliceAsync(HttpClient client, World w, int month)
    {
        using var response = await client.GetAsync(Uri(w, $"tables/{w.Instances[month]}"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static decimal? Number(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDecimal(),
            JsonValueKind.String => decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture),
            _ => null,
        };

    private static Uri Uri(World w, string tail)
        => new($"/api/v1/documents/{w.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/{tail}", UriKind.Relative);

    private EcrApiFactory Boot(World w, Meanwhile? collection = null)
        => new(sql)
        {
            LayoutRegistry = new OneYearVersion(w.Doc.TemplateVersionId, w.Doc.SheetDefId),
            ExtraServices = collection is null
                ? null
                : services => services.AddScoped<ICellSourceCatalog>(
                    sp => new CatalogWithCollection(ActivatorUtilities.CreateInstance<CellSourceCatalog>(sp), collection)),
        };

    /// <summary>New points of March and the job of the collection for them, outside the request that waits for it.</summary>
    private static Task CollectMarchAsync(EcrApiFactory app, World w, int hours, decimal value)
    {
        using var apart = ExecutionContext.SuppressFlow();
        return Task.Run(async () =>
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            var binding = w.Bound[3].Binding;
            var tag = await (
                    from b in db.CellSourceBindings
                    where b.Id == binding
                    join m in db.EntityFieldMaps on b.EntityFieldMapId equals m.Id
                    select new { m.SourceEntityId, m.SourceField })
                .SingleAsync();
            var from = new DateTime(Year, 3, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(-5);
            var store = new CollectionStore(db, new TestClock(Now));
            var run = await store.StartRunAsync(tag.SourceEntityId, from, from.AddDays(31), false, null, CancellationToken.None);
            await store.UpsertRawPointsAsync(
                run, tag.SourceEntityId,
                [.. Enumerable.Range(1, hours).Select(h => new SourceDataPoint(tag.SourceField, from.AddHours(h), value, null, null, "Good"))],
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
                new MaterializeTask(
                    tag.SourceEntityId, w.Doc.ProjectId, w.Doc.DocumentId, w.Instances[3], Period(3), from, from.AddDays(31)),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
        });
    }

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"login: {login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    /// <summary>January, March and July of one year sheet; the columns of March and July are bound and each month has its value of PI.</summary>
    private async Task<World> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(
            Period(1), columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var instances = new Dictionary<int, long> { [1] = doc.TableInstanceId };
        foreach (var month in new[] { 3, 7 })
        {
            instances[month] = (await builder.AddPeriodInstanceAsync(doc, new PeriodKey(Period(month)))).TableInstanceId;
        }

        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        foreach (var period in await db.Periods.Where(p => p.ProjectId == doc.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        await db.TemplateVersions.Where(v => v.Id == doc.TemplateVersionId)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));

        var rowKey = await db.TableRows.Where(r => r.TableInstanceId == doc.TableInstanceId).Select(r => r.RowKeyValue).SingleAsync();
        var bound = await BindAsync(db, doc, instances, rowKey);
        return new World(builder, doc, instances, rowKey, bound, await AddUserAsync(db, doc.ProjectId));
    }

    private static async Task<Dictionary<int, (int Column, string Code, int Binding)>> BindAsync(
        EcrDbContext db, TestDocument doc, Dictionary<int, long> instances, string rowKey)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var source = new DataSource(EcrCode.Create($"PIY{tag}"), Name("Year layout"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"PiyEnt{tag}", RegistrySourceKind.External);
        entity.Deactivate();
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        var map = EntityFieldMap.ToColumn(entity.Id, $"Meter_{tag}", doc.MonthColumnDefIds[2]);
        db.EntityFieldMaps.Add(map);
        await db.SaveChangesAsync();

        var author = await db.Users.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var bound = new Dictionary<int, (int, string, int)>();
        foreach (var (month, value) in new[] { (3, OfMarch), (7, OfJuly) })
        {
            var columnId = doc.MonthColumnDefIds[month - 1];
            var binding = CellSourceBinding.Create(
                map.Id, doc.TableDefId, columnId, rowKey, AggregationKind.Sum, isStep: false, CellWindowSpec.CalendarMonth,
                allowManualOverride: true, author, Now);
            db.CellSourceBindings.Add(binding);
            await db.SaveChangesAsync();
            var from = new DateTime(Year, month, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(-5);
            db.CellSourceValues.Add(new CellSourceValue(
                binding.Id, instances[month], Period(month), value, 100m, 30, from, from.AddDays(31), from.AddDays(31)));
            await db.SaveChangesAsync();
            bound[month] = (columnId, await db.ColumnDefs.Where(c => c.Id == columnId).Select(c => c.Code).SingleAsync(), binding.Id);
        }

        return bound;
    }

    private static async Task<string> AddUserAsync(EcrDbContext db, int projectId)
    {
        var name = $"piy_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        var role = new Role(EcrCode.Create($"PIY{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("Year layout"));
        db.Users.Add(user);
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        db.RolePermissions.AddRange(new RolePermission(role.Id, "Document.View"), new RolePermission(role.Id, EditRules.OverrideFormulaPermission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Write));
        await db.SaveChangesAsync();
        return name;
    }

    private static int Period(int month) => (Year * 100) + month;

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>What happens once between the first read of the values of PI and the rest of the request.</summary>
    private sealed class Meanwhile
    {
        public Func<Task>? Next { get; set; }

        public int Ran { get; private set; }

        public async Task RunAsync()
        {
            if (Next is { } next)
            {
                Next = null;
                await next();
                Ran++;
            }
        }
    }

    private sealed class CatalogWithCollection(ICellSourceCatalog inner, Meanwhile collection) : ICellSourceCatalog
    {
        public async Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadRoutedValuesAsync(
            long documentId, int tableDefId, IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct)
        {
            var values = await inner.ReadRoutedValuesAsync(documentId, tableDefId, ownerPeriods, ct);
            await collection.RunAsync();
            return values;
        }

        public Task<CellSourceBindingSet> ForVersionAsync(int templateVersionId, CancellationToken ct) => inner.ForVersionAsync(templateVersionId, ct);

        public Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadValuesAsync(long tableInstanceId, int periodKey, CancellationToken ct)
            => inner.ReadValuesAsync(tableInstanceId, periodKey, ct);

        public Task<IReadOnlyDictionary<int, decimal?>> LockValuesAsync(
            long tableInstanceId, int periodKey, IReadOnlyCollection<int> bindingIds, CancellationToken ct)
            => inner.LockValuesAsync(tableInstanceId, periodKey, bindingIds, ct);

        public Task<IReadOnlyDictionary<int, decimal?>> LockRoutedValuesAsync(
            long documentId, int tableDefId, IReadOnlyDictionary<int, int> ownerPeriods, CancellationToken ct)
            => inner.LockRoutedValuesAsync(documentId, tableDefId, ownerPeriods, ct);

        public Task InvalidateTableAsync(int tableDefId, CancellationToken ct) => inner.InvalidateTableAsync(tableDefId, ct);
    }

    /// <summary>One version with a sheet of the whole year: the real registry reads the versions of all tests in the shared database.</summary>
    private sealed class OneYearVersion(int versionId, int sheetId) : ITemplateLayoutRegistry
    {
        public bool HasAny => true;

        public bool IsYearVersion(int templateVersionId) => templateVersionId == versionId;

        public bool IsYearSheet(int sheetDefId) => sheetDefId == sheetId;

        public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
