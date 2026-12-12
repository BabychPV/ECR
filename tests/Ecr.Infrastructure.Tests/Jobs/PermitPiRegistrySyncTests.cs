// tests/Ecr.Infrastructure.Tests/Jobs/PermitPiRegistrySyncTests.cs
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// CALC-PI PR-2a (integ-calc-pi-2 AC-1): прапорці звітних форм і дати шапки дозволу наповнюються з вʼюхи PI AF
/// <c>PermitDocument_V</c> НАЯВНИМ синком довідника (<see cref="RegistrySyncJob"/>), лише конфігурацією: сутність виду
/// <see cref="SourceEntityKind.TemplateView"/>, ключ <c>Permit_Number</c>, дати дії з <c>Start_Date</c>/<c>End_Date</c>
/// (кінець включний), мапінг атрибутів на поля шапки; довідник шапки — <see cref="RegistrySourceKind.Hybrid"/>.
/// Ручна правка в ECR перемагає: поле, яке останньою правила людина, синк не перезаписує (<c>RegistryConflictKeptManual</c>).
/// </summary>
/// <remarks>
/// ⚠ Справжній SQL Server; підроблене лише джерело (рядки вʼюхи, як їх дає PI SQL Client — Bool, DateTime, дати ISO).
/// Мутація (доказ): у <c>RegistrySyncPlanner.PlanField</c> прибрати гілку Hybrid + людина → <c>ConflictKeptManual</c> —
/// ручне «false» E2 стає «true» з джерела, тест червоніє.
/// </remarks>
[Collection("SqlServer")]
public sealed class PermitPiRegistrySyncTests(SqlServerFixture sql)
{
    private const string View = "PermitDocument_V";

    private static readonly DateTime Now = new(2026, 12, 10, 7, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-1")]
    public async Task Прапорці_й_дати_з_PermitDocument_V_а_ручна_правка_в_ECR_перемагає()
    {
        var stand = await ArrangeAsync();
        await using var provider = BuildProvider();

        // Джерело: обидва дозволи мають Flert_300 = true; N2 ще й TOx = true.
        stand.Rows.Add(Row(stand.N1, flert300: true, tox: false, issue: new DateTime(2025, 12, 1), "2026-01-01", "2026-12-31", actualEnd: null));
        stand.Rows.Add(Row(stand.N2, flert300: true, tox: true, issue: null, "2026-07-01", "2027-12-31", actualEnd: new DateTime(2027, 3, 31)));

        try
        {
            await RunAsync(provider, stand);

            // E1 (усе писав синк): прапорець, дата видачі, вікно дії [2026-01-01, 2027-01-01) з включного End_Date.
            Assert.True(await BoolAsync(stand.E1, stand.Form300));
            Assert.False(await BoolAsync(stand.E1, stand.Tox));
            Assert.Equal(new DateTime(2025, 12, 1), await DateAsync(stand.E1, stand.IssueDate));
            Assert.Equal(new ValidityWindow(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1)), await WindowAsync(stand.E1));

            // E2: Form_300 останньою правила ЛЮДИНА (false) — лишається false, подія «ручне значення збережено»;
            // TOx і дату фактичного закінчення писав синк — вони з джерела.
            Assert.False(await BoolAsync(stand.E2, stand.Form300));
            Assert.True(await BoolAsync(stand.E2, stand.Tox));
            Assert.Equal(new DateTime(2027, 3, 31), await DateAsync(stand.E2, stand.ActualEnd));
            var kept = Assert.Single(
                await EventsAsync(stand), e => e.Status == CollectionCoverage.RegistryConflictKeptManual);
            Assert.Contains("Form_300", kept.Details, StringComparison.Ordinal);

            // Повтор із тим самим джерелом: ручне значення й далі не перезаписується.
            await RunAsync(provider, stand);
            Assert.False(await BoolAsync(stand.E2, stand.Form300));
        }
        finally
        {
            await DeactivateAsync(stand);
        }
    }

    // ─── Стенд ──────────────────────────────────────────────────────────────

    private async Task<Stand> ArrangeAsync()
    {
        await using var db = Context();

        var registry = new RegistryDef(EcrCode.Create($"PRM_PI{_tag}"), Text("Permit header"), isTemporal: true);
        registry.SwitchSource(RegistrySourceKind.Hybrid);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();

        var fields = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordinal = 0;
        foreach (var (code, type) in new[]
                 {
                     ("Permit_Number", CellDataType.String), ("Issue_Date", CellDataType.Date),
                     ("Actual_End_Date", CellDataType.Date), ("Form_300", CellDataType.Bool), ("TOx", CellDataType.Bool),
                 })
        {
            var field = new RegistryFieldDef(registry.Id, EcrCode.Create(code), Text(code), type, ++ordinal);
            db.RegistryFieldDefs.Add(field);
            await db.SaveChangesAsync();
            fields[code] = field.Id;
        }

        var dataSource = new DataSource(
            EcrCode.Create($"PIPRM{_tag}"), Text("PI AF RTQP"), ExternalTransport.PiSqlClient, "af.test", "secret");
        db.DataSources.Add(dataSource);
        await db.SaveChangesAsync();

        // Конфігурація — та сама, що адміністратор робить у UI джерел (вʼюха з каталогу, довідник, ключ, дати, мапінг).
        var entity = new SourceEntity(dataSource.Id, View, RegistrySourceKind.Hybrid, SourceEntityKind.TemplateView);
        entity.BindRegistry(registry.Id);
        entity.SetKeyAttribute("Permit_Number");
        entity.ConfigureRegistrySync(RegistryMissingPolicy.MarkOrphaned, "Start_Date", "End_Date", validToInclusive: true);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        db.EntityFieldMaps.AddRange(
            EntityFieldMap.ToRegistryField(entity.Id, "Flert_300", fields["Form_300"]),
            EntityFieldMap.ToRegistryField(entity.Id, "TOx", fields["TOx"]),
            EntityFieldMap.ToRegistryField(entity.Id, "Issue_Date", fields["Issue_Date"]),
            EntityFieldMap.ToRegistryField(entity.Id, "Actual_End_Date", fields["Actual_End_Date"]));

        var svcId = await db.Users.Where(u => u.UserName == IntegrationActor.UserName).Select(u => u.Id).FirstAsync();
        // Людина — будь-хто, крім svc-integration; невідомий автор (NULL, правка до RT-04) синк теж вважає людиною.
        int? humanId = null;

        // E1 — усе писав синк; E2 — Form_300 = false руками (людина), решта — синк.
        var n1 = $"N1-{_tag}";
        var n2 = $"N2-{_tag}";
        var e1 = new RegistryEntry(registry.Id, EcrCode.Create($"E1_{_tag}"), Text("E1"));
        var e2 = new RegistryEntry(registry.Id, EcrCode.Create($"E2_{_tag}"), Text("E2"));
        e1.MarkChangedBy(svcId);
        e2.MarkChangedBy(svcId);
        db.RegistryEntries.AddRange(e1, e2);
        await db.SaveChangesAsync();

        Value(db, e1.Id, fields["Permit_Number"], CellDataType.String, n1, svcId);
        Value(db, e1.Id, fields["Form_300"], CellDataType.Bool, false, svcId);
        Value(db, e1.Id, fields["TOx"], CellDataType.Bool, false, svcId);
        Value(db, e2.Id, fields["Permit_Number"], CellDataType.String, n2, svcId);
        Value(db, e2.Id, fields["Form_300"], CellDataType.Bool, false, humanId);
        Value(db, e2.Id, fields["TOx"], CellDataType.Bool, false, svcId);

        db.RegistryExternalKeys.AddRange(
            new RegistryExternalKey(e1.Id, dataSource.Id, n1),
            new RegistryExternalKey(e2.Id, dataSource.Id, n2));
        await db.SaveChangesAsync();

        return new Stand(
            entity.Id, dataSource.Id, e1.Id, e2.Id, n1, n2,
            fields["Form_300"], fields["TOx"], fields["Issue_Date"], fields["Actual_End_Date"]);
    }

    private static void Value(EcrDbContext db, long entryId, int fieldId, CellDataType type, object? value, int? by)
    {
        var v = new RegistryValue(entryId, fieldId);
        v.Set(type, value, null);
        v.MarkChangedBy(by);
        db.RegistryValues.Add(v);
    }

    private static SourceRow Row(
        string number, bool flert300, bool tox, DateTime? issue, string start, string end, DateTime? actualEnd)
        => new(
            Guid.NewGuid().ToString("D"),
            number,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Permit_Number"] = number,
                ["Flert_300"] = flert300,
                ["TOx"] = tox,
                ["Issue_Date"] = issue,
                ["Actual_End_Date"] = actualEnd,
                ["Start_Date"] = start,
                ["End_Date"] = end,
            });

    private async Task RunAsync(ServiceProvider provider, Stand stand)
    {
        await using var db = Context();
        var job = new RegistrySyncJob(
            db,
            [new FakeView(stand)],
            new IntegrationActor(db, new JobActorScope()),
            new TestClock(Now),
            provider.GetRequiredService<IServiceScopeFactory>(),
            null);

        await job.ExecuteAsync(stand.EntityId, CancellationToken.None);
    }

    private ServiceProvider BuildProvider()
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(sql.ConnectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);
        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(new NoHttpRequestUser(), sp.GetRequiredService<JobActorScope>()));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        return services.BuildServiceProvider();
    }

    private async Task DeactivateAsync(Stand stand)
    {
        await using var db = Context();
        var entity = await db.SourceEntities.FirstAsync(e => e.Id == stand.EntityId);
        entity.Deactivate();
        await db.SaveChangesAsync();
    }

    private async Task<bool?> BoolAsync(long entryId, int fieldId)
    {
        await using var db = Context();
        return await db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryEntryId == entryId && v.RegistryFieldDefId == fieldId)
            .Select(v => v.ValueBool)
            .SingleAsync();
    }

    private async Task<DateTime?> DateAsync(long entryId, int fieldId)
    {
        await using var db = Context();
        return await db.RegistryValues.AsNoTracking()
            .Where(v => v.RegistryEntryId == entryId && v.RegistryFieldDefId == fieldId)
            .Select(v => v.ValueDate)
            .SingleOrDefaultAsync();
    }

    private async Task<ValidityWindow> WindowAsync(long entryId)
    {
        await using var db = Context();
        return (await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == entryId)).Window;
    }

    private async Task<List<CollectionCoverage>> EventsAsync(Stand stand)
    {
        await using var db = Context();
        return await db.CollectionCoverages.AsNoTracking()
            .Where(c => c.SourceEntityId == stand.EntityId && c.Status != null)
            .OrderBy(c => c.Id)
            .ToListAsync();
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed record Stand(
        int EntityId, int DataSourceId, long E1, long E2, string N1, string N2,
        int Form300, int Tox, int IssueDate, int ActualEnd)
    {
        public List<SourceRow> Rows { get; } = [];
    }

    /// <summary>Вʼюха RTQP: рядок = дозвіл, колонки = атрибути (PI-FLOW-C2 <see cref="IExternalDataSource.ReadEntityRowsAsync"/>).</summary>
    private sealed class FakeView(Stand stand) : IExternalDataSource
    {
        public ExternalTransport Transport => ExternalTransport.PiSqlClient;

        public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceEntityDescriptor>>([]);

        public Task<SourceElementsResult> DiscoverElementsAsync(int dataSourceId, string root, CancellationToken ct)
            => throw new InvalidOperationException("Вʼюха читається рядками, не переліком елементів.");

        public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct)
            => throw new InvalidOperationException("Синк довідника не читає часових рядів.");

        public Task<CurrentValuesResult> ReadCurrentAsync(int dataSourceId, IReadOnlyCollection<string> paths, CancellationToken ct)
            => throw new InvalidOperationException("Вʼюха читається рядками, не поточними значеннями.");

        public Task<SourceRowsResult?> ReadEntityRowsAsync(SourceRowsQuery query, CancellationToken ct)
        {
            Assert.Equal(SourceEntityKind.TemplateView, query.Kind);
            Assert.Equal(View, query.Name);
            return Task.FromResult<SourceRowsResult?>(new SourceRowsResult([.. stand.Rows], IsComplete: true));
        }
    }

    /// <summary><c>Ecr.Api.Auth.CurrentUser</c> поза HTTP-запитом: анонімний.</summary>
    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId
            => throw new InvalidOperationException("ICurrentUser використано поза запитом: HttpContext немає.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
