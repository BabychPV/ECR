using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ integ-calc-subject (DESIGN-pi-composition-methodology §4–5): розрахунок-суб'єкт на РЕАЛЬНОМУ SQL Server крізь справжні
/// <see cref="RunCalcSubjectHandler"/> → <see cref="CalcSubjectEvaluator"/> → <c>ScriptCalculationModule</c> →
/// <see cref="CalcSubjectStore"/>: результати без документа (AC-5), повторний прогін заміняє попередній, погоджений період
/// незмінний (AC-3).
/// </summary>
/// <remarks>
/// Джерело — фейковий <see cref="IExternalTableSource"/> (у FLERT тест не ходить). Періоди — 2098xx.
/// Мутаційні докази (локально, не комітити): прибрати перевірку <c>Approved</c> у <c>CalcSubjectStore.CompleteRunAsync</c> —
/// червоніє <see cref="Погодження_між_перевіркою_й_записом_не_дає_замінити_числа"/>; прибрати <c>EnsureOpenAsync</c> у
/// обробнику разом із нею — червоніє <see cref="Погоджений_період_не_перераховується"/>.
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectRunSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2098, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прогін_пише_результати_без_документа_і_повтор_заміняє_попередній()
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", 5m), Row("EF3", 0.5m)];

        var first = await RunAsync(f, 209803);
        Assert.Equal(3, first.SourceRows);
        Assert.Equal(3, first.ResultRows);
        Assert.Equal(0, first.RowsWithoutVersion);

        // Межі періоду — параметрами: перший день місяця (включно) і перший день наступного (виключно).
        Assert.Equal(new DateOnly(2098, 3, 1), f.Source.LastParameters!["PeriodStart"]);
        Assert.Equal(new DateOnly(2098, 4, 1), f.Source.LastParameters!["PeriodEnd"]);

        await using (var db = f.Builder.CreateContext())
        {
            var rows = await db.CalculationResults.AsNoTracking()
                .Where(r => r.PeriodKey == 209803 && r.CalcSubjectId == f.SubjectId)
                .ToListAsync();
            Assert.Equal(3, rows.Count);
            Assert.All(rows, r => Assert.Null(r.DocumentId));
            Assert.Equal(["EF1|20", "EF2|10", "EF3|1"], Shape(rows.Select(r => (r.SourceRowKey, r.Value))));

            var run = await db.CalculationRuns.AsNoTracking().SingleAsync(r => r.Id == first.RunId);
            Assert.Null(run.ProjectId);
            Assert.Equal(f.SubjectId, run.CalcSubjectId);
            Assert.Equal(CalculationRun.CurrentStatus, run.Status);
        }

        f.Source.Rows = [Row("EF1", 1m), Row("EF4", 2m)];
        var second = await RunAsync(f, 209803);

        await using var check = f.Builder.CreateContext();
        var current = await new CalcSubjectStore(check, new CalculationResultStore(check, new TestClock(Now)))
            .ReadResultsAsync(f.SubjectId, 209803, 100, default);
        Assert.Equal(["EF1|2", "EF4|4"], Shape(current.Select(r => (r.SourceRowKey, r.Value))));
        Assert.Equal(
            CalculationRun.SupersededStatus,
            await check.CalculationRuns.Where(r => r.Id == first.RunId).Select(r => r.Status).SingleAsync());

        var period = await check.CalcSubjectPeriods.AsNoTracking().SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209803);
        Assert.Equal((second.RunId, 2, 2), (period.LastRunId!.Value, period.SourceRows, period.ResultRows));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Погоджений_період_не_перераховується()
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209804);
        await ApproveAsync(f, 209804);

        f.Source.Rows = [Row("EF1", 99m)];
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209804));
        Assert.Equal("ECR-CALC-0409", refused.ErrorCode);
        Assert.Equal(RunCalcSubjectHandler.PeriodApprovedKey, refused.Details!["messageKey"]);

        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209804));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Погодження_між_перевіркою_й_записом_не_дає_замінити_числа()
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209805);

        // Прогін пройшов перевірку «відкритий» і рахує; тим часом період погоджують.
        long runId;
        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            runId = await store.StartRunAsync(f.SubjectId, 209805, 7, Now, default);
        }

        await ApproveAsync(f, 209805);

        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
            var output = new CalculationOutput(0, "EF1", [new CalculationOutputValue(f.VersionId, null, "Y", 777m, f.UnitId)], []);
            var written = await store.CompleteRunAsync(runId, f.SubjectId, 209805, [output], 1, null, null, Now, default);
            Assert.False(written);
        }

        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209805));
        await using var check = f.Builder.CreateContext();
        Assert.Equal(0, await check.CalculationResults.CountAsync(r => r.CalculationRunId == runId));
        Assert.Equal("Failed", await check.CalculationRuns.Where(r => r.Id == runId).Select(r => r.Status).SingleAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-5")]
    public async Task Результати_суб_єкта_не_видно_документним_читачам_і_власник_рівно_один()
    {
        var f = await ArrangeAsync();
        var document = await f.Builder.BuildAsync(periodKey: 209806, columnCount: 2, rowCount: 1);

        // Документний результат того самого періоду — через проєктний прогін, як пише оркестратор.
        long docRun;
        await using (var db = f.Builder.CreateContext())
        {
            var run = new CalculationRun(document.ProjectId, 209806, null, Now);
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            docRun = run.Id;
            var results = new CalculationResultStore(db, new TestClock(Now));
            await results.WriteResultsAsync(
                docRun,
                [new CalculationOutput(document.DocumentId, "R1", [new CalculationOutputValue(f.VersionId, null, "Y", 3m, f.UnitId)], [])],
                default);
            await db.SaveChangesAsync();
            var tracked = await db.CalculationRuns.SingleAsync(r => r.Id == docRun);
            tracked.Complete("Succeeded", Now, null, null);
            tracked.MakeCurrent();
            await db.SaveChangesAsync();
        }

        var before = await DocumentReadAsync(f, document.DocumentId);
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", 1m)];
        var subjectRun = await RunAsync(f, 209806);
        Assert.Equal(before, await DocumentReadAsync(f, document.DocumentId));

        await using var check = f.Builder.CreateContext();
        var subjectIds = await check.CalculationResults.AsNoTracking()
            .Where(r => r.CalculationRunId == subjectRun.RunId).Select(r => r.Id).ToListAsync();
        Assert.Equal(2, subjectIds.Count);
        var inView = await check.Database
            .SqlQuery<int>(
                $"SELECT COUNT(*) AS Value FROM rpt.v_CalculationResult WHERE CalculationRunId IN ({docRun}, {subjectRun.RunId})")
            .SingleAsync();
        Assert.Equal(1, inView);

        // CK_CRes_Owner: ні документа, ні суб'єкта — і обидва — відмова 547.
        foreach (var (doc, subject) in new (string, string)[] { ("NULL", "NULL"), (document.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture), f.SubjectId.ToString(System.Globalization.CultureInfo.InvariantCulture)) })
        {
            // Ідентифікатори — числа з тесту, не ввід.
            var insert = $"""
                INSERT calc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, CalcSubjectId,
                                               OutputCode, Value, UnitId, Kind)
                VALUES (209806, NEXT VALUE FOR calc.CalculationResultSeq, {subjectRun.RunId}, {f.VersionId}, {doc}, {subject},
                        N'Y', 1, {f.UnitId}, 0);
                """;
            var ex = await Assert.ThrowsAsync<SqlException>(() => check.Database.ExecuteSqlRawAsync(insert));
            Assert.Equal(547, ex.Number);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Два_суб_єкти_одного_періоду_мають_кожен_свій_актуальний_прогін()
    {
        var a = await ArrangeAsync();
        var b = await ArrangeAsync();
        a.Source.Rows = [Row("EF1", 1m)];
        b.Source.Rows = [Row("EF1", 2m)];

        var runA = await RunAsync(a, 209807);
        var runB = await RunAsync(b, 209807);

        await using var check = a.Builder.CreateContext();
        var statuses = await check.CalculationRuns.AsNoTracking()
            .Where(r => r.Id == runA.RunId || r.Id == runB.RunId).Select(r => r.Status).ToListAsync();
        Assert.All(statuses, s => Assert.Equal(CalculationRun.CurrentStatus, s));
        Assert.Equal(["EF1|2"], await CurrentShapeAsync(a, 209807));
        Assert.Equal(["EF1|4"], await CurrentShapeAsync(b, 209807));
    }

    /// <summary>
    /// ✎ integ-flert-methodologies: відхилений скриптом рядок — без результату, решта рахується; кількість — у підсумку прогону,
    /// рядки — у профілі прогону як проблеми CategoryRuleRejected (ключ і причина).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Відхилений_рядок_лічиться_і_пишеться_в_прогін__решта_рахується()
    {
        var f = await ArrangeAsync(Rejecting);
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", -1m), Row("EF3", 1m)];

        var result = await RunAsync(f, 209808);

        Assert.Equal((3, 2, 1), (result.SourceRows, result.ResultRows, result.RowsRejected));
        Assert.Equal("EF2", Assert.Single(result.Rejections).RowKey);
        Assert.Equal(["EF1|20", "EF3|2"], await CurrentShapeAsync(f, 209808));
        await using var check = f.Builder.CreateContext();
        var run = await check.CalculationRuns.AsNoTracking().SingleAsync(r => r.Id == result.RunId);
        Assert.Equal(CalculationRun.CurrentStatus, run.Status);
        Assert.Contains("\"rowsRejected\":1", run.ModulesProfileJson, StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"CategoryRuleRejected\",\"rowKey\":\"EF2\"", run.ModulesProfileJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ integ-flert-methodologies: прогін, у якому скрипт відхилив УСІ рядки, — Failed з причиною і НЕ заміняє попередній
    /// актуальний прогін: числа періоду лишаються, період дивиться на старий прогін.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Прогін_де_відхилено_всі_рядки_Failed_і_не_заміняє_попередній()
    {
        var f = await ArrangeAsync(Rejecting);
        f.Source.Rows = [Row("EF1", 10m)];
        var good = await RunAsync(f, 209809);

        f.Source.Rows = [Row("EF1", -1m), Row("EF2", -2m)];
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209809));
        Assert.Equal(RunCalcSubjectHandler.NoResultsKey, refused.Details!["messageKey"]);
        Assert.Equal("2", refused.Details["rowsRejected"]);

        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209809));
        await using var check = f.Builder.CreateContext();
        var runs = await check.CalculationRuns.AsNoTracking()
            .Where(r => r.CalcSubjectId == f.SubjectId && r.PeriodKey == 209809).OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(2, runs.Count);
        Assert.Equal(CalculationRun.CurrentStatus, runs[0].Status);
        Assert.Equal("Failed", runs[1].Status);
        Assert.Contains("\"rowsRejected\":2", runs[1].ModulesProfileJson, StringComparison.Ordinal);
        var period = await check.CalcSubjectPeriods.AsNoTracking().SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209809);
        Assert.Equal(good.RunId, period.LastRunId);
    }

    /// <summary>Порожній місяць (рядків джерела немає) — не відмова: прогін успішний, нуль результатів.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Порожній_місяць_не_є_відмовою()
    {
        var f = await ArrangeAsync(Rejecting);
        f.Source.Rows = [];

        var result = await RunAsync(f, 209810);

        Assert.Equal((0, 0, 0), (result.SourceRows, result.ResultRows, result.RowsRejected));
    }

    private const string Rejecting = "rows from FLERT;\nreject when row.Volume < 0;\noutput Y: kg = row.Volume * 2;";

    // ─── Допоміжне ────────────────────────────────────────────────────────────

    private sealed record Fixture(TestDocumentBuilder Builder, int SubjectId, int VersionId, int UnitId, FakeTableSource Source);

    private async Task<Fixture> ArrangeAsync(string text = "rows from FLERT;\noutput Y: kg = row.Volume * 2;")
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

        var methodology = new Methodology(EcrCode.Create("CS_" + tag), Name("subject"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("SRC_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2098, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unitId, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);

        var subject = new CalcSubject(
            "FLERT_TEST_" + tag, "Test " + tag, source.Id,
            "SELECT EFID, StartTime, Volume FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();

        return new Fixture(builder, subject.Id, version.Id, unitId, new FakeTableSource());
    }

    private static object?[] Row(string efid, decimal volume) => [efid, new DateTime(2098, 3, 5, 10, 0, 0), volume];

    private async Task<CalcSubjectRunResult> RunAsync(Fixture f, int periodKey)
    {
        await using var provider = Provider(f.Source);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>()
            .RunAsync(f.SubjectId, periodKey, 7, CancellationToken.None);
    }

    private async Task ApproveAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
        Assert.Equal(CalcSubjectApproveOutcome.Approved, await store.ApproveAsync(f.SubjectId, periodKey, 7, Now, default));
    }

    private static async Task<List<string>> CurrentShapeAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)))
            .ReadResultsAsync(f.SubjectId, periodKey, 100, default);
        return Shape(rows.Select(r => (r.SourceRowKey, r.Value)));
    }

    private static async Task<List<string>> DocumentReadAsync(Fixture f, long documentId)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalculationResultStore(db, new TestClock(Now)).ReadCurrentAsync(documentId, 209806, default);
        return [.. rows.Select(r => $"{r.SourceRowKey}|{r.OutputCode}|{r.Value:0.####}").Order(StringComparer.Ordinal)];
    }

    private static List<string> Shape(IEnumerable<(string? Key, decimal Value)> rows)
        => [.. rows.Select(r => $"{r.Key}|{r.Value:0.####}").Order(StringComparer.Ordinal)];

    private ServiceProvider Provider(FakeTableSource source)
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
        services.AddSingleton<IExternalTableSource>(source);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Джерело-фейк SQL: віддає задані рядки і запам'ятовує параметри.</summary>
    private sealed class FakeTableSource : IExternalTableSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public IReadOnlyDictionary<string, object?>? LastParameters { get; private set; }

        public ExternalTransport Transport => ExternalTransport.Sql;

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId,
            string queryKey,
            string? fallbackQuery,
            IReadOnlyDictionary<string, object?> parameters,
            int maxRows,
            CancellationToken ct)
        {
            LastParameters = parameters;
            return Task.FromResult(new ExternalTable(["EFID", "StartTime", "Volume"], [.. Rows.Select(r => (IReadOnlyList<object?>)r)], false));
        }
    }
}
