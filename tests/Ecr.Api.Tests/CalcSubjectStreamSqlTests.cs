using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3, AC-5, AC-7): потік розрахунку на РЕАЛЬНОМУ SQL Server крізь справжні
/// <see cref="CalcSubjectSyncHandler"/> → <c>CalcSubjectSyncStore</c> → <see cref="RunCalcSubjectHandler"/>: рядки
/// зберігаються ОДИН раз, видно в кількох проєктах, звірка видаляє зниклі події, запобіжник порожнього джерела, збій не рухає
/// водяний знак.
/// </summary>
/// <remarks>
/// Джерело — фейкова вʼюха (<see cref="IExternalTableSource"/> + <see cref="IExternalEventIdSource"/>), у PI тест не ходить.
/// Мутаційні докази (локально, не комітити): прибрати запобіжник «джерело порожнє» в <c>SyncPlan.Reconcile</c> — червоніє
/// <see cref="Порожнє_джерело_нічого_не_видаляє"/>; у <c>CalcSubjectSyncStore.CommitSyncAsync</c> не видаляти
/// <c>DeleteKeys</c> — червоніє <see cref="Синк_зберігає_рядки_раз_а_звірка_видаляє_зниклу_подію"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectStreamSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Синк_зберігає_рядки_раз_а_звірка_видаляє_зниклу_подію()
    {
        var f = await ArrangeAsync();
        f.View.Ids = ["E1", "E2", "E3"];
        f.View.Rows =
        [
            Row("E1", Utc(2026, 3, 5), "North", 10m),
            Row("E2", Utc(2026, 3, 6), "South", 5m),
            Row("E3", Utc(2027, 1, 10), "North", 1m), // у пільговому вікні — збережено, але поза періодами проєктів
        ];

        var first = await SyncAsync(f);

        Assert.Equal(3, first.RowsUpserted);
        Assert.Equal([202603, 202701], first.EnqueuedPeriods);
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(3, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
            var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
            Assert.Equal(("Succeeded", 3), (state.LastStatus, state.SourceRows));
            Assert.Equal(Utc(2027, 1, 10).AddHours(1), state.WatermarkModified);
        }

        // Людина 10.12: один рядок — у двох проєктах; рядок у пільговому вікні — поза проєктами.
        var scope = await ScopeAsync(f);
        Assert.Equal([f.ProjectA, f.ProjectB], scope["E1"]);
        Assert.Equal([f.ProjectA], scope["E2"]);
        Assert.Empty(scope["E3"]);

        // Прогін рахує рядок ОДИН раз, хоч його бачать два проєкти.
        var run = await RunAsync(f, 202603);
        Assert.Equal((2, 2), (run.SourceRows, run.ResultRows));

        // Подія E2 зникла з джерела → рядок видалено, відкритий березень — знову в черзі.
        f.View.Ids = ["E1", "E3"];
        f.View.Rows = [];
        var second = await SyncAsync(f);
        Assert.Equal(1, second.RowsDeleted);
        Assert.Equal([202603], second.EnqueuedPeriods);
        await using var check = f.Builder.CreateContext();
        Assert.Equal(["E1", "E3"], await check.CalcSubjectSourceRows.Where(r => r.CalcSubjectId == f.SubjectId)
            .OrderBy(r => r.RowKey).Select(r => r.RowKey).ToListAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Порожнє_джерело_нічого_не_видаляє()
    {
        var f = await ArrangeAsync();
        f.View.Ids = ["E1", "E2"];
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m), Row("E2", Utc(2026, 4, 5), "North", 2m)];
        await SyncAsync(f);

        f.View.Ids = [];
        f.View.Rows = [];
        var result = await SyncAsync(f);

        Assert.Equal((0, 2), (result.RowsDeleted, result.SkippedDeletes));
        await using var db = f.Builder.CreateContext();
        Assert.Equal(2, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
        var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
        Assert.Equal(2, state.SkippedDeletes);
        Assert.Contains(SyncPlan.SourceEmptyReason, state.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Збій_читання_лишає_водяний_знак_і_рядки()
    {
        var f = await ArrangeAsync();
        f.View.Ids = ["E1"];
        f.View.Rows = [Row("E1", Utc(2026, 3, 5), "North", 1m)];
        await SyncAsync(f);

        f.View.Failure = new InvalidOperationException("view read failed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SyncAsync(f));

        await using var db = f.Builder.CreateContext();
        var state = await db.CalcSubjectSyncStates.AsNoTracking().SingleAsync(s => s.CalcSubjectId == f.SubjectId);
        Assert.Equal("Failed", state.LastStatus);
        Assert.Equal(Utc(2026, 3, 5).AddHours(1), state.WatermarkModified);
        Assert.Equal(1, await db.CalcSubjectSourceRows.CountAsync(r => r.CalcSubjectId == f.SubjectId));
    }

    private sealed record Fixture(TestDocumentBuilder Builder, int SubjectId, int ProjectA, int ProjectB, FakeView View);

    private async Task<Fixture> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var projectA = (await builder.BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).ProjectId;
        var projectB = (await builder.BuildAsync(periodKey: 202603, columnCount: 1, rowCount: 1)).ProjectId;

        int methodologyId, dataSourceId, entityId;
        await using (var db = builder.CreateContext())
        {
            var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            var methodology = new Methodology(EcrCode.Create("ST_" + tag), Name("stream"));
            db.Methodologies.Add(methodology);
            var source = new DataSource(EcrCode.Create("SRCS_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            db.DataSources.Add(source);
            await db.SaveChangesAsync();

            var text = "rows from FLERT;\noutput Y: kg = row.Volume * 2;";
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
            version.SetScript(text, ScriptCompiler.Hash(text));
            version.Publish(2, "test", new DateOnly(2025, 1, 1), testsPassed: true, Now);
            db.MethodologyVersions.Add(version);
            var entity = new SourceEntity(source.Id, "VIEW_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();
            var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unitId, 1);
            output.SetPerSubstance(false);
            db.MethodologyOutputs.Add(output);
            await db.SaveChangesAsync();
            (methodologyId, dataSourceId, entityId) = (methodology.Id, source.Id, entity.Id);
        }

        var config = new CalcSubjectStreamDto(
            null, "STREAM_" + tag, "Stream " + tag, dataSourceId, entityId, ["EventId"], null, methodologyId, "Event", true,
            "EventId", "Modified", null, null, null, null, "None", null, null, false, null,
            [], [], [], [],
            [
                new CalcSubjectProjectLinkDto(projectA, 0, 20, []),
                new CalcSubjectProjectLinkDto(projectB, 0, 0, [new CalcSubjectRuleDto("Field", "Equals", "North")]),
            ]);
        int subjectId;
        await using (var provider = Provider(new FakeView()))
        await using (var scope = provider.CreateAsyncScope())
        {
            subjectId = await scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>().SaveAsync(null, config, default);
        }

        return new Fixture(builder, subjectId, projectA, projectB, new FakeView());
    }

    private static DateTime Utc(int y, int m, int d) => new(y, m, d, 10, 0, 0, DateTimeKind.Utc);

    private static object?[] Row(string id, DateTime start, string field, decimal volume) => [id, start, start.AddHours(1), field, volume];

    private async Task<CalcSubjectSyncResult> SyncAsync(Fixture f)
    {
        await using var provider = Provider(f.View);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CalcSubjectSyncHandler>().SyncAsync(f.SubjectId, 7, CancellationToken.None);
    }

    private async Task<CalcSubjectRunResult> RunAsync(Fixture f, int periodKey)
    {
        await using var provider = Provider(f.View);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>().RunAsync(f.SubjectId, periodKey, 7, CancellationToken.None);
    }

    private async Task<Dictionary<string, IReadOnlyList<int>>> ScopeAsync(Fixture f)
    {
        await using var provider = Provider(f.View);
        await using var scope = provider.CreateAsyncScope();
        var admin = scope.ServiceProvider.GetRequiredService<ICalcSubjectStreamAdminStore>();
        var links = await admin.ProjectsAsync(f.SubjectId, default);
        var rows = await admin.ReadAllRowsAsync(f.SubjectId, default);
        return rows.ToDictionary(
            r => r.RowKey,
            r => ProjectScope.ProjectsOf(r.RowDate, r.SourceTime, RowUnpacker.Lookup(CalcSubjectValues.FromJson(r.ValuesJson)), links));
    }

    private ServiceProvider Provider(FakeView view)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        services.AddSingleton<ICurrentUser>(Substitute.For<ICurrentUser>());
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddSingleton<IExternalTableSource>(view);
        services.AddSingleton<IExternalEventIdSource>(view);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Вʼюха-підробка: EventId, StartTime, Modified, Field, Volume.</summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public IReadOnlyCollection<string> Ids { get; set; } = [];

        public Exception? Failure { get; set; }

        public ExternalTransport Transport => ExternalTransport.Sql;

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
            => Failure is not null
                ? throw Failure
                : Task.FromResult(new ExternalTable(
                    ["EventId", "StartTime", "Modified", "Field", "Volume"], [.. Rows.Select(r => (IReadOnlyList<object?>)r)], false));

        public Task<ExternalEventIds> ReadEventIdsAsync(
            int dataSourceId, string view, string idColumn, string rangeColumn, DateTime fromUtc, DateTime toUtc, int maxIds, CancellationToken ct)
            => Task.FromResult(new ExternalEventIds(Ids, false));

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn) => "SELECT * FROM " + view;
    }
}
