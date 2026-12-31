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
public sealed partial class CalcSubjectRunSqlTests(SqlServerFixture sql)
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
    public async Task A_stream_marked_as_a_shadow_after_the_check_of_the_service_is_not_approved()
    {
        var compared = await ArrangeAsync();
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209803);

        // The service has seen an ordinary stream; the mark is saved before the approval is written.
        await using var db = f.Builder.CreateContext();
        await db.CalcSubjects.Where(s => s.Id == f.SubjectId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ShadowOfId, (int?)compared.SubjectId));
        var outcome = await Store(db).ApproveAsync(f.SubjectId, 209803, 7, Now, default);

        Assert.Equal(
            CalcSubjectPeriodStatus.Open,
            await db.CalcSubjectPeriods.Where(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209803).Select(p => p.Status).SingleAsync());
        Assert.Equal(CalcSubjectApproveOutcome.Shadow, outcome);

        // Without the mark the same month is approved.
        await db.CalcSubjects.Where(s => s.Id == f.SubjectId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ShadowOfId, (int?)null));
        await ApproveAsync(f, 209803);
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
            var outcome = await store.CompleteRunAsync(runId, f.SubjectId, 209805, [output], 1, [], null, null, Now, default);
            Assert.Equal(CalcSubjectCompleteOutcome.PeriodApproved, outcome);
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

        // ✎ fx-calc-subject-followups AC-7: відхилений рядок — справжній рядок calc.CalculationIssue прогону (ключ, номер, причина).
        var issue = Assert.Single(await IssuesAsync(f, result.RunId));
        Assert.Equal(("EF2", 2, CalculationIssue.CategoryRuleRejectedKind), (issue.RowKey, issue.RowNumber, issue.Kind));
        Assert.Equal((f.SubjectId, (long?)null, (int?)null, 209808), (issue.CalcSubjectId!.Value, issue.DocumentId, issue.TableDefId, issue.PeriodKey));
        Assert.Contains("Volume", issue.Reason, StringComparison.Ordinal);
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

        // AC-7: усі відхилені — прогін Failed, а проблеми записано за ним (ключ і причина кожного рядка).
        Assert.Equal(["EF1", "EF2"], [.. (await IssuesAsync(f, runs[1].Id)).Select(i => i.RowKey).Order(StringComparer.Ordinal)]);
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

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-8: частково відхилений прогін, що заміщує попередній результат періоду, — з попередженням
    /// (кількість відхилених і заміщений прогін) у результаті, підсумку прогону й журналі задачі. Перший прогін періоду
    /// (заміщувати нічого) попередження не має.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-8")]
    public async Task Частковий_прогін_після_повного_заміщує_його_з_попередженням()
    {
        var f = await ArrangeAsync(Rejecting);
        f.Source.Rows = [Row("EF1", 10m), Row("EF2", -1m)];
        var first = await RunAsync(f, 209701);
        Assert.Null(first.Warning);

        f.Source.Rows = [Row("EF1", 10m), Row("EF2", 1m), Row("EF3", 1m)];
        var full = await RunAsync(f, 209701);
        Assert.Null(full.Warning);

        f.Source.Rows = [Row("EF1", 10m), Row("EF2", -1m), Row("EF3", -1m)];
        var partial = await RunAsync(f, 209701);

        // ✎ fx-calc-issues-purge AC-4: попередній прочитано до блокування запису — «may replace … last seen», не твердження.
        Assert.Equal($"partial run: 2 of 3 rows rejected, may replace previous result of the period (last seen before write: run {full.RunId}, 3 results)", partial.Warning);
        Assert.True(Ecr.Application.Ports.JobProgressMessageCodec.TryDecode(Ecr.Infrastructure.Jobs.CalcSubjectRunJob.ProgressMessage(partial), out var told));
        Assert.StartsWith(partial.Warning!, told.Params!["details"], StringComparison.Ordinal);
        await using var check = f.Builder.CreateContext();
        var profile = await check.CalculationRuns.Where(r => r.Id == partial.RunId).Select(r => r.ModulesProfileJson).SingleAsync();
        Assert.Contains("\"warning\":\"partial run: 2 of 3 rows rejected", profile, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-2: відмова 0409, що прийшла не від «погоджено» (тут — з рушія), переводить прогін у
    /// Failed, а не лишає його Running назавжди.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Відмова_0409_з_рушія_переводить_прогін_у_Failed()
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        var evaluator = Substitute.For<ICalcSubjectEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<CalcSubjectEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<CalcSubjectEvaluation>(new BusinessRuleException(Ecr.Domain.Errors.ErrorCodes.MethodologyConflict, "conflict in engine")));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209702, evaluator));
        Assert.Equal("ECR-CALC-0409", refused.ErrorCode);

        await using var check = f.Builder.CreateContext();
        var run = await check.CalculationRuns.AsNoTracking().SingleAsync(r => r.CalcSubjectId == f.SubjectId && r.PeriodKey == 209702);
        Assert.Equal(("Failed", "conflict in engine"), (run.Status, run.ErrorMessage));
        Assert.NotNull(run.FinishedAt);
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-1: стратегія повторів EF повторює всю дію запису, коли зв'язок упав на вже успішному
    /// COMMIT, — другий виклик із тим самим прогоном моделює цей повтор: результати й проблеми не дублюються, відповідь та сама.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-1")]
    public async Task Повтор_запису_після_COMMIT_не_дублює_результатів_і_проблем()
    {
        var f = await ArrangeAsync();
        long runId;
        await using (var db = f.Builder.CreateContext())
        {
            runId = await Store(db).StartRunAsync(f.SubjectId, 209703, 7, Now, default);
        }

        var output = new CalculationOutput(0, "EF1", [new CalculationOutputValue(f.VersionId, null, "Y", 5m, f.UnitId)], []);
        CalcSubjectRejection[] rejected = [new("EF2", "row.Volume < 0", 2)];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var db = f.Builder.CreateContext();
            Assert.Equal(
                CalcSubjectCompleteOutcome.Written,
                await Store(db).CompleteRunAsync(runId, f.SubjectId, 209703, [output], 2, rejected, null, null, Now, default));
        }

        await using var check = f.Builder.CreateContext();
        Assert.Equal(1, await check.CalculationResults.CountAsync(r => r.CalculationRunId == runId));
        Assert.Single(await IssuesAsync(f, runId));
        Assert.Equal(["EF1|5"], await CurrentShapeAsync(f, 209703));
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-3: два прогони одного періоду — старіший (менший Id, раніше стартував), що дописався
    /// пізніше, не перезаписує чисел новішого: відповідь <see cref="CalcSubjectCompleteOutcome.NewerRunCurrent"/>, прогін Failed.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Старіший_прогін_не_перезаписує_результатів_новішого()
    {
        var f = await ArrangeAsync();
        long older, newer;
        await using (var db = f.Builder.CreateContext())
        {
            older = await Store(db).StartRunAsync(f.SubjectId, 209704, 7, Now, default);
            newer = await Store(db).StartRunAsync(f.SubjectId, 209704, 7, Now, default);
        }

        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(CalcSubjectCompleteOutcome.Written, await Store(db).CompleteRunAsync(newer, f.SubjectId, 209704, [Output(f, 2m)], 1, [], null, null, Now, default));
        }

        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(CalcSubjectCompleteOutcome.NewerRunCurrent, await Store(db).CompleteRunAsync(older, f.SubjectId, 209704, [Output(f, 1m)], 1, [], null, null, Now, default));
        }

        Assert.Equal(["EF1|2"], await CurrentShapeAsync(f, 209704));
        await using var check = f.Builder.CreateContext();
        Assert.Equal(0, await check.CalculationResults.CountAsync(r => r.CalculationRunId == older));
        Assert.Equal("Failed", await check.CalculationRuns.Where(r => r.Id == older).Select(r => r.Status).SingleAsync());
        var period = await check.CalcSubjectPeriods.AsNoTracking().SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209704);
        Assert.Equal(newer, period.LastRunId);
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-4: погодження, що приходить МІЖ читанням стану періоду і фіксацією запису, чекає на запис
    /// (UPDLOCK, HOLDLOCK): тут воно з LOCK_TIMEOUT не дочікується (1222), і погоджений період ніколи не отримує нових чисел.
    /// Без блокування погодження проходить посеред запису — і погоджений період отримує результати прогону (червоне).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-4")]
    public async Task Погодження_посеред_запису_чекає_на_блокування_періоду()
    {
        var f = await ArrangeAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209705);

        long runId;
        await using (var db = f.Builder.CreateContext())
        {
            runId = await Store(db).StartRunAsync(f.SubjectId, 209705, 7, Now, default);
        }

        int? approveError = null;
        await using (var db = f.Builder.CreateContext())
        {
            var inner = new CalculationResultStore(db, new TestClock(Now));
            var racing = Substitute.For<ICalculationResultStore>();
            racing.WriteResultsAsync(Arg.Any<long>(), Arg.Any<IReadOnlyList<CalculationOutput>>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    // Стан періоду вже прочитано в транзакції запису — погодження з іншого з'єднання.
                    approveError = await TryApproveAsync(f, 209705);
                    await inner.WriteResultsAsync(call.Arg<long>(), call.Arg<IReadOnlyList<CalculationOutput>>(), call.Arg<CancellationToken>());
                });
            await new CalcSubjectStore(db, racing).CompleteRunAsync(runId, f.SubjectId, 209705, [Output(f, 7m)], 1, [], null, null, Now, default);
        }

        await using var check = f.Builder.CreateContext();
        var period = await check.CalcSubjectPeriods.AsNoTracking().SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209705);
        Assert.Equal(1222, approveError);
        Assert.Equal((CalcSubjectPeriodStatus.Open, (long?)runId), (period.Status, period.LastRunId));
        Assert.Equal(["EF1|7"], await CurrentShapeAsync(f, 209705));
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-4: понад <see cref="ICalculationResultStore.BulkWriteThreshold"/> результатів прогону суб'єкта
    /// йдуть SqlBulkCopy у транзакції запису — з власником-суб'єктом (CalcSubjectId, DocumentId NULL; CK_CRes_Owner перевіряється).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-4")]
    public async Task Великий_прогін_пише_результати_масово_з_власником_суб_єктом()
    {
        var f = await ArrangeAsync();
        var count = ICalculationResultStore.BulkWriteThreshold + 1;
        f.Source.Rows = [.. Enumerable.Range(1, count).Select(i => Row($"EF{i:D4}", i))];

        var result = await RunAsync(f, 209706);

        Assert.Equal((count, count), (result.SourceRows, result.ResultRows));
        await using var check = f.Builder.CreateContext();
        var owners = await check.CalculationResults.AsNoTracking()
            .Where(r => r.CalculationRunId == result.RunId)
            .GroupBy(r => new { r.CalcSubjectId, HasDocument = r.DocumentId != null })
            .Select(g => new { g.Key.CalcSubjectId, g.Key.HasDocument, Rows = g.Count() })
            .ToListAsync();
        var only = Assert.Single(owners);
        Assert.Equal((f.SubjectId, false, count), (only.CalcSubjectId!.Value, only.HasDocument, only.Rows));
        Assert.Equal(CalculationRun.CurrentStatus, await check.CalculationRuns.Where(r => r.Id == result.RunId).Select(r => r.Status).SingleAsync());
    }

    private const string Rejecting = "rows from FLERT;\nreject when row.Volume < 0;\noutput Y: kg = row.Volume * 2;";

    // ─── Допоміжне ────────────────────────────────────────────────────────────

    private sealed record Fixture(TestDocumentBuilder Builder, int SubjectId, int VersionId, int UnitId, FakeTableSource Source);

    private async Task<Fixture> ArrangeAsync(string text = "rows from FLERT;\noutput Y: kg = row.Volume * 2;")
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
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

    private async Task<CalcSubjectRunResult> RunAsync(Fixture f, int periodKey, ICalcSubjectEvaluator? evaluator = null)
    {
        await using var provider = Provider(f.Source, evaluator);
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

    private static CalcSubjectStore Store(EcrDbContext db) => new(db, new CalculationResultStore(db, new TestClock(Now)));

    private static CalculationOutput Output(Fixture f, decimal value)
        => new(0, "EF1", [new CalculationOutputValue(f.VersionId, null, "Y", value, f.UnitId)], []);

    private static async Task<List<CalculationIssue>> IssuesAsync(Fixture f, long runId)
    {
        await using var db = f.Builder.CreateContext();
        return await db.CalculationIssues.AsNoTracking().Where(i => i.CalculationRunId == runId).ToListAsync();
    }

    /// <summary>Погодження періоду з окремого з'єднання з LOCK_TIMEOUT 2 с; повертає номер помилки SQL або <c>null</c> — погоджено.</summary>
    private async Task<int?> TryApproveAsync(Fixture f, int periodKey)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SET LOCK_TIMEOUT 2000;
            UPDATE calc.CalcSubjectPeriod SET Status = 1, ApprovedAt = SYSUTCDATETIME(), ApprovedByUserId = 7
             WHERE CalcSubjectId = @s AND PeriodKey = @p AND Status = 0;
            """;
        command.Parameters.AddWithValue("@s", f.SubjectId);
        command.Parameters.AddWithValue("@p", periodKey);
        try
        {
            await command.ExecuteNonQueryAsync();
            return null;
        }
        catch (SqlException ex)
        {
            return ex.Number;
        }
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
        return [.. rows.Select(r => FormattableString.Invariant($"{r.SourceRowKey}|{r.OutputCode}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];
    }

    private static List<string> Shape(IEnumerable<(string? Key, decimal Value)> rows)
        => [.. rows.Select(r => FormattableString.Invariant($"{r.Key}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];

    private ServiceProvider Provider(FakeTableSource source, ICalcSubjectEvaluator? evaluator = null)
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
        if (evaluator is not null)
        {
            services.AddScoped<ICalcSubjectEvaluator>(_ => evaluator);
        }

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
