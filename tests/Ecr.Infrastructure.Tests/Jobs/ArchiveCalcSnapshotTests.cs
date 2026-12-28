using System.Globalization;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P4, §10.4 / §15.2): знімок обчислених значень у <c>arc.usp_ArchiveYear</c> —
/// прогони <c>Current</c>, їхні результати й прив'язки таблиць періоду переїжджають у <c>arc.*</c> разом із даними, а
/// <c>arc.v_Calc*Eff</c> читає знімок для періоду з маркером і живі <c>calc.*</c>/<c>cfg.*</c> — без нього.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Кожен тест бере СВІЙ далекий період (2038/2039), якого не торкається жоден інший тест збірки, і повертає його в
/// гарячу схему в <c>finally</c> (<c>arc.usp_RestoreYear</c>): процедури працюють з партицією цілком.
/// </para>
/// <para>
/// Мутації (виконано локально 15.12, по одній на правило): прибрати копію знімка з КРОКУ 1 — червоний
/// «знімок_у_еталоні», «повтор_після_збою», «лише_свій»; прибрати очищення знімка без маркера — червоний
/// «повтор_після_збою» (повтор кидає 50010: звірка бачить подвоєння); ⚠ прибрати лише знімок зі звірки 50010 — тести
/// ЗЕЛЕНІ: розбіжність джерела й копії в межах одного прогону без тригера не відтворити (на columnstore arc.* тригери
/// заборонені), тож ця гілка доведена лише разом з очищенням; маркер у гілці «вже заархівовано» — червоний «без_знімка»; не
/// видаляти знімок у <c>usp_RestoreYear</c> — червоний «повернення_прибирає_лише_свій»; фільтр маркера в
/// <c>arc.v_CalcBindingEff</c> прибрано — червоний «зміна_прив'язки».
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchiveCalcSnapshotTests(SqlServerFixture sql)
{
    private const int ReferencePeriod = 203801;
    private const int RetryPeriod = 203802;
    private const int LegacyPeriod = 203803;
    private const int OwnPeriod = 203804;
    private const int OtherYearPeriod = 203904;
    private const int PurgePeriod = 203807;
    private const int PurgeNeighbourPeriod = 203907;
    private const int MismatchPeriod = 203808;
    private const int BackfillPeriod = 203809;
    private const int ApprovedPeriod = 203810;
    private const int MovedPeriod = 203811;

    private static readonly string[] SnapshotTables =
        ["arc.CalculationResult", "arc.CalcSnapshotRun", "arc.CalcSnapshotBinding", "arc.CalcSnapshotPeriod"];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.4 (P4)")]
    public async Task Знімок_у_еталоні_і_зміна_прив_язки_після_архівації_не_змінює_архівних_значень()
    {
        var (doc, seed) = await ArrangeAsync(ReferencePeriod);
        var restored = false;
        await ArchiveAsync(doc.ProjectId, ReferencePeriod);
        try
        {
            // Знімок: лише прогін Current (замінений — ні), його два результати, обидві прив'язки таблиці; маркер — на
            // головному прогоні журналу.
            await AssertSnapshotAsync(ReferencePeriod, doc, seed);
            Assert.Equal(
                await ScalarAsync<long>($"""
                    SELECT MIN(Id) FROM itg.ArchiveRun WHERE ProjectId = {doc.ProjectId} AND Direction = N'ToArchive'
                       AND FromPeriodKey = {ReferencePeriod} AND Status = N'Completed'
                    """),
                await ScalarAsync<long>($"SELECT ArchiveRunId FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {ReferencePeriod}"));

            // Еталон B70 несе знімок: кількості видів 7–10 — рівно ті, що лежать в архіві періоду (у періоді можуть бути й
            // документи попередніх прогонів тесту), і непорожні суми хешів.
            var entry = await ReferenceEntryAsync(ReferencePeriod);
            Assert.Equal(await CountAsync("arc.CalculationResult", ReferencePeriod), entry["cr"]!.GetValue<long>());
            Assert.Equal(await CountAsync("arc.CalcSnapshotRun", ReferencePeriod), entry["sr"]!.GetValue<long>());
            Assert.Equal(await CountAsync("arc.CalcSnapshotBinding", ReferencePeriod), entry["sb"]!.GetValue<long>());
            Assert.Equal(1, entry["sm"]!.GetValue<long>());
            Assert.NotEqual("0", entry["crh"]!.GetValue<string>());
            Assert.NotEqual("0", entry["sbh"]!.GetValue<string>());

            // F-11: гарячих копій результатів знімка вже немає — оновлювати нічого.
            Assert.Equal(0, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}"));

            // Після архівації: прив'язку змінено й вимкнено, прогін замінено — наживо.
            await ExecuteAsync($"""
                UPDATE cfg.CalculationBinding SET IsActive = 0, OutputCode = N'OUT_X' WHERE Id = {seed.BindingA};
                UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE Id = {seed.CurrentRunId};
                """);

            // ⛔ Архівні значення — ті самі: «чинні джерела» періоду з маркером — знімок.
            Assert.Equal(
                ("OUT_A", true, true),
                await BindingAsync(ReferencePeriod, seed.BindingA));
            Assert.Equal(3.75m, await ScalarAsync<decimal>(
                $"SELECT SUM(Value) FROM arc.v_CalcResultEff WHERE PeriodKey = {ReferencePeriod} AND DocumentId = {doc.DocumentId}"));
            Assert.Equal(seed.CurrentRunId, await ScalarAsync<long>($"""
                SELECT Id FROM arc.v_CalcRunEff
                 WHERE PeriodKey = {ReferencePeriod} AND ProjectId = {doc.ProjectId} AND Status = N'Current'
                """));

            await RestoreAsync(doc.ProjectId, ReferencePeriod);
            restored = true;

            // Повернення прибрало знімок — період знову читає живі джерела.
            foreach (var table in SnapshotTables)
            {
                Assert.Equal(0, await CountAsync(table, ReferencePeriod));
            }

            Assert.Equal(("OUT_X", false, false), await BindingAsync(ReferencePeriod, seed.BindingA));
            // F-11: повернення поклало результати знімка назад у calc.* — ті самі числа.
            Assert.Equal(3.75m, await ScalarAsync<decimal>(
                $"SELECT SUM(Value) FROM arc.v_CalcResultEff WHERE PeriodKey = {ReferencePeriod} AND DocumentId = {doc.DocumentId} AND CalculationRunId = {seed.CurrentRunId}"));
        }
        finally
        {
            if (!restored)
            {
                await RestoreAsync(doc.ProjectId, ReferencePeriod);
            }
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.4 (P4)")]
    public async Task Повтор_після_збою_кроку_2_не_дублює_знімок()
    {
        var (doc, seed) = await ArrangeAsync(RetryPeriod);

        // Збій — у транзакції КРОКУ 2, на вставці маркера: знімок КРОКУ 1 уже скопійовано, партиції ще не звільнено.
        await ExecuteAsync($"""
            CREATE TRIGGER arc.TR_CalcSnapshotFailTest ON arc.CalcSnapshotPeriod AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {RetryPeriod})
                    THROW 50997, N'Штучний збій маркера знімка (тест P4).', 1;
            END
            """);
        try
        {
            try
            {
                var error = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, RetryPeriod));
                Assert.Equal(50997, error.Number);
            }
            finally
            {
                await ExecuteAsync("DROP TRIGGER arc.TR_CalcSnapshotFailTest;");
            }

            // Відкат: дані в гарячій схемі, маркера немає — «чинні джерела» періоду живі, хоч копія знімка лежить.
            Assert.Equal(2, await CountAsync("doc.CellValue", RetryPeriod));
            Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", RetryPeriod));
            Assert.Equal(2, await DocCountAsync(RetryPeriod, doc));
            Assert.Equal(0, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM arc.v_CalcResultEff WHERE PeriodKey = {RetryPeriod} AND IsSnapshot = 1"));

            await ArchiveAsync(doc.ProjectId, RetryPeriod);

            // ⛔ Повтор не подвоїв знімка (і звірка 50010 його пропустила).
            await AssertSnapshotAsync(RetryPeriod, doc, seed);
            Assert.Equal(1, await CountAsync("arc.CalcSnapshotPeriod", RetryPeriod));
        }
        finally
        {
            await RestoreAsync(doc.ProjectId, RetryPeriod);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window П6 (без дозаповнення)")]
    public async Task Гілка_вже_заархівовано_не_доробляє_знімка_року_без_нього()
    {
        var (doc, _) = await ArrangeAsync(LegacyPeriod);
        await ArchiveAsync(doc.ProjectId, LegacyPeriod);
        try
        {
            // Рік, заархівований до P4: знімка й маркера немає, гарячі результати на місці (повертаємо копії, які прибрала
            // нова процедура, і прибираємо те, що вона записала в знімок).
            await ExecuteAsync($"""
                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                     OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId)
                SELECT PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                       OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId
                  FROM arc.CalculationResult WHERE PeriodKey = {LegacyPeriod};
                DELETE FROM arc.CalcSnapshotPeriod  WHERE PeriodKey = {LegacyPeriod};
                DELETE FROM arc.CalculationResult   WHERE PeriodKey = {LegacyPeriod};
                DELETE FROM arc.CalcSnapshotRun     WHERE PeriodKey = {LegacyPeriod};
                DELETE FROM arc.CalcSnapshotBinding WHERE PeriodKey = {LegacyPeriod};
                """);
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

            // Повторний виклик — гілка «уже заархівовано» (джерело порожнє, архів на місці).
            await ArchiveAsync(doc.ProjectId, LegacyPeriod);

            var after = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.DoesNotContain(ArchiveFingerprint.Diff(before, after), d => d.Table != ArchiveFingerprint.ArchiveRunTable);
            Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", LegacyPeriod));
            Assert.Equal(
                ("Completed", "Період уже заархівовано: джерело порожнє, архів на місці."),
                await LastRunAsync(doc.ProjectId));

            // Без маркера «чинні джерела» — живі, як сьогодні.
            Assert.Equal(0, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM arc.v_CalcResultEff WHERE PeriodKey = {LegacyPeriod} AND IsSnapshot = 1"));
            Assert.Equal(3.75m, await ScalarAsync<decimal>($"""
                SELECT SUM(e.Value) FROM arc.v_CalcResultEff AS e
                  JOIN arc.v_CalcRunEff AS r ON r.Id = e.CalculationRunId AND r.Status = N'Current'
                 WHERE e.PeriodKey = {LegacyPeriod} AND e.DocumentId = {doc.DocumentId}
                """));
        }
        finally
        {
            await RestoreAsync(doc.ProjectId, LegacyPeriod);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window П1, §0 (лише свій рік)")]
    public async Task Повернення_прибирає_лише_знімок_свого_року_а_відбиток_інших_років_той_самий()
    {
        var (other, _) = await ArrangeAsync(OtherYearPeriod);
        var (own, _) = await ArrangeAsync(OwnPeriod);
        var ownRestored = false;

        await ArchiveAsync(other.ProjectId, OtherYearPeriod);
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.Contains(before.Buckets, b => b is { Table: "arc.CalculationResult", PeriodKey: OtherYearPeriod, Count: > 0 });

            await ArchiveAsync(own.ProjectId, OwnPeriod);
            try
            {
                var archived = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
                ArchiveFingerprint.AssertUnchanged(before, archived, exceptYear: OwnPeriod / 100);
                var diff = ArchiveFingerprint.Diff(before, archived);
                foreach (var table in SnapshotTables)
                {
                    Assert.Contains(diff, d => d.Table == table && d.PeriodKey == OwnPeriod && d.Measure == "COUNT_BIG");
                }

                await RestoreAsync(own.ProjectId, OwnPeriod);
                ownRestored = true;

                var restored = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
                ArchiveFingerprint.AssertUnchanged(before, restored, exceptYear: OwnPeriod / 100);
                Assert.Equal(
                    [ArchiveFingerprint.ArchiveRunTable],
                    ArchiveFingerprint.Diff(before, restored).Select(d => d.Table).Distinct());
                Assert.Equal(1, await CountAsync("arc.CalcSnapshotPeriod", OtherYearPeriod));
                Assert.Equal(2, await DocCountAsync(OtherYearPeriod, other));
            }
            finally
            {
                if (!ownRestored)
                {
                    await RestoreAsync(own.ProjectId, OwnPeriod);
                }
            }
        }
        finally
        {
            await RestoreAsync(other.ProjectId, OtherYearPeriod);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.4 (P4)")]
    public async Task Повторний_прогін_скриптів_архіву_ідемпотентний_і_не_чіпає_arc()
    {
        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

        for (var pass = 0; pass < 2; pass++)
        {
            await RunScriptAsync("12-archive-tables.sql");
            await RunScriptAsync("03-archive-proc.sql");
        }

        foreach (var name in new[] { "arc.CalcSnapshotPeriod", "arc.CalcSnapshotRun", "arc.CalcSnapshotBinding" })
        {
            Assert.Equal(1, await ScalarAsync<int>($"SELECT COUNT(*) FROM sys.tables WHERE object_id = OBJECT_ID(N'{name}')"));
        }

        foreach (var name in new[] { "arc.v_CalcResultEff", "arc.v_CalcRunEff", "arc.v_CalcBindingEff" })
        {
            Assert.Equal(1, await ScalarAsync<int>($"SELECT COUNT(*) FROM sys.views WHERE object_id = OBJECT_ID(N'{name}')"));
        }

        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    /// <summary>
    /// ✎ F-11 (рішення власника 17.12): перенесення прибирає гарячі результати знімка року — лише після порядкової звірки з
    /// архівом; результат заміненого прогону й інший рік лишаються; звіт <c>rpt.v_CalculationResult</c> дає ті самі числа до,
    /// після і після повернення; повернення кладе рядки назад тотожно (той самий JSON), а повтор архівації — без дублів.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F-11 (власник 17.12)")]
    public async Task Перенесення_прибирає_гарячі_результати_знімка_а_повернення_кладе_їх_тотожно()
    {
        var (neighbour, _) = await ArrangeAsync(PurgeNeighbourPeriod);
        var (doc, seed) = await ArrangeAsync(PurgePeriod);
        var hotBefore = await HotResultsJsonAsync(doc);
        var neighbourBefore = await HotResultsJsonAsync(neighbour);
        var reportBefore = await ReportJsonAsync(doc);
        Assert.Contains("1.5", reportBefore, StringComparison.Ordinal);
        var restored = false;

        await ArchiveAsync(doc.ProjectId, PurgePeriod);
        try
        {
            // Гаряча таблиця: лишився тільки результат заміненого прогону (у знімок він не йде); знімок — два рядки.
            Assert.Equal(0, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}"));
            Assert.Equal(1, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.OldRunId}"));
            Assert.Equal(2, await DocCountAsync(PurgePeriod, doc));
            Assert.Equal(neighbourBefore, await HotResultsJsonAsync(neighbour));
            Assert.Equal("Completed", (await LastRunAsync(doc.ProjectId)).Status);

            // Звіт заархівованого року — ті самі числа (джерело — знімок).
            Assert.Equal(reportBefore, await ReportJsonAsync(doc));

            await RestoreAsync(doc.ProjectId, PurgePeriod);
            restored = true;

            // Повернення: рядок у рядок ті самі (ключі, прогони, значення), знімок прибрано, звіт той самий.
            Assert.Equal(hotBefore, await HotResultsJsonAsync(doc));
            Assert.Equal(0, await DocCountAsync(PurgePeriod, doc));
            Assert.Equal(reportBefore, await ReportJsonAsync(doc));

            // Повторна архівація після повернення — знімок заново, гарячих копій немає, нічого не задвоєно.
            await ArchiveAsync(doc.ProjectId, PurgePeriod);
            restored = false;
            Assert.Equal(2, await DocCountAsync(PurgePeriod, doc));
            Assert.Equal(1, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE PeriodKey = {PurgePeriod} AND DocumentId = {doc.DocumentId}"));
            Assert.Equal(reportBefore, await ReportJsonAsync(doc));

            await RestoreAsync(doc.ProjectId, PurgePeriod);
            restored = true;
            Assert.Equal(hotBefore, await HotResultsJsonAsync(doc));
        }
        finally
        {
            if (!restored)
            {
                await RestoreAsync(doc.ProjectId, PurgePeriod);
            }
        }
    }

    /// <summary>
    /// ✎ F-11: гаряча копія розійшлася зі знімком між звіркою КРОКУ 1 і прибиранням (тут — тригер на маркері в тій самій
    /// транзакції КРОКУ 2) — 50019: нічого не видалено, весь КРОК 2 відкочено, прогін <c>Failed</c>, знахідка в журналі;
    /// повтор без розбіжності переносить рік.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F-11 (власник 17.12)")]
    public async Task Розбіжність_гарячої_копії_зі_знімком_не_видаляє_нічого_і_прогін_Failed()
    {
        var (doc, seed) = await ArrangeAsync(MismatchPeriod);
        var hotBefore = await HotResultsJsonAsync(doc);
        var issuesBefore = await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM aud.ConsistencyIssue WHERE RuleCode = N'ARCHIVE_GAP' AND EntityId = {MismatchPeriod}");

        await ExecuteAsync($"""
            CREATE TRIGGER arc.TR_CalcPurgeMismatchTest ON arc.CalcSnapshotPeriod AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE PeriodKey = {MismatchPeriod})
                    UPDATE calc.CalculationResult SET Value = Value + 0.0000000000000001
                     WHERE PeriodKey = {MismatchPeriod} AND CalculationRunId = {seed.CurrentRunId} AND SourceRowKey = N'R2';
            END
            """);
        try
        {
            try
            {
                var error = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, MismatchPeriod));
                Assert.Equal(50019, error.Number);
            }
            finally
            {
                await ExecuteAsync("DROP TRIGGER arc.TR_CalcPurgeMismatchTest;");
            }

            // Нічого не втрачено: гарячі результати ті самі (і правка тригера відкотилася), дані документа на місці.
            Assert.Equal(hotBefore, await HotResultsJsonAsync(doc));
            Assert.Equal(2, await CountAsync("doc.CellValue", MismatchPeriod));
            Assert.Equal(0, await CountAsync("arc.CalcSnapshotPeriod", MismatchPeriod));
            Assert.Equal("Failed", (await LastRunAsync(doc.ProjectId)).Status);
            Assert.Equal(issuesBefore + 1, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM aud.ConsistencyIssue WHERE RuleCode = N'ARCHIVE_GAP' AND EntityId = {MismatchPeriod}"));

            // Повтор без розбіжності — рік переноситься, гарячі копії прибрано.
            await ArchiveAsync(doc.ProjectId, MismatchPeriod);
            Assert.Equal(0, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}"));
            Assert.Equal(2, await DocCountAsync(MismatchPeriod, doc));
        }
        finally
        {
            await RestoreAsync(doc.ProjectId, MismatchPeriod);
        }

        Assert.Equal(hotBefore, await HotResultsJsonAsync(doc));
    }

    /// <summary>
    /// ✎ F-11: рік, перенесений до прибирання (знімок є, гарячі копії лишилися), дочищає повторний виклик — гілка «вже
    /// заархівовано»; копія з розбіжністю там же — 50019 і нічого не видалено.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "F-11 (власник 17.12)")]
    public async Task Гілка_вже_заархівовано_дочищає_гарячі_копії_року_перенесеного_до_F11()
    {
        var (doc, seed) = await ArrangeAsync(BackfillPeriod);
        var hotBefore = await HotResultsJsonAsync(doc);
        await ArchiveAsync(doc.ProjectId, BackfillPeriod);
        try
        {
            // Стан до F-11: копії знімка лежать і в calc.*; одна — з іншим значенням.
            await ExecuteAsync($"""
                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                     OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId)
                SELECT PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                       OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId
                  FROM arc.CalculationResult WHERE PeriodKey = {BackfillPeriod} AND DocumentId = {doc.DocumentId};
                UPDATE calc.CalculationResult SET Value = Value + 1
                 WHERE PeriodKey = {BackfillPeriod} AND CalculationRunId = {seed.CurrentRunId} AND SourceRowKey = N'R1';
                """);

            var error = await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, BackfillPeriod));
            Assert.Equal(50019, error.Number);
            Assert.Equal(2, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}"));

            // Розбіжність усунуто — повторний виклик дочищає копії; архів не змінено.
            await ExecuteAsync($"""
                UPDATE calc.CalculationResult SET Value = Value - 1
                 WHERE PeriodKey = {BackfillPeriod} AND CalculationRunId = {seed.CurrentRunId} AND SourceRowKey = N'R1';
                """);
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            await ArchiveAsync(doc.ProjectId, BackfillPeriod);
            Assert.Equal(0, await ScalarAsync<int>(
                $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {seed.CurrentRunId}"));
            Assert.Equal(
                ("Completed", "Період уже заархівовано: джерело порожнє, архів на місці."),
                await LastRunAsync(doc.ProjectId));
            var after = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.DoesNotContain(ArchiveFingerprint.Diff(before, after), d => d.Table != ArchiveFingerprint.ArchiveRunTable);
        }
        finally
        {
            await RestoreAsync(doc.ProjectId, BackfillPeriod);
        }

        Assert.Equal(hotBefore, await HotResultsJsonAsync(doc));
    }

    /// <summary>Гарячі результати документа — упорядкований JSON усіх колонок для звірки «рядок у рядок».</summary>
    private Task<string> HotResultsJsonAsync(TestDocument doc)
        => ScalarAsync<string>($"""
            SELECT (SELECT PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                           OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId
                      FROM calc.CalculationResult WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId}
                     ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES)
            """);

    /// <summary>Рядки <c>rpt.v_CalculationResult</c> документа — те, що бачить звіт.</summary>
    private Task<string> ReportJsonAsync(TestDocument doc)
        => ScalarAsync<string>($"""
            SELECT (SELECT ResultId, ProjectId, DocumentId, PeriodKey, MethodologyVersionId, OutputCode, SourceRowKey,
                           Value, UnitId, Kind, CalculationRunId, RunFinishedAt
                      FROM rpt.v_CalculationResult WHERE PeriodKey = {doc.PeriodKey.Value} AND DocumentId = {doc.DocumentId}
                     ORDER BY ResultId FOR JSON PATH, INCLUDE_NULL_VALUES)
            """);

    /// <summary>Знімок документа: лише прогін Current (замінений — ні), його два результати, обидві прив'язки таблиці.</summary>
    /// <remarks>Звужено до свого документа: у періоді можуть лишатися документи попередніх прогонів тесту на тій самій базі.</remarks>
    private async Task AssertSnapshotAsync(int period, TestDocument doc, CalcSnapshotSeed seed)
    {
        Assert.Equal(seed.CurrentRunId, await ScalarAsync<long>(
            $"SELECT Id FROM arc.CalcSnapshotRun WHERE PeriodKey = {period} AND ProjectId = {doc.ProjectId}"));
        Assert.Equal(2, await DocCountAsync(period, doc));
        Assert.Equal(3.75m, await ScalarAsync<decimal>(
            $"SELECT SUM(Value) FROM arc.CalculationResult WHERE PeriodKey = {period} AND DocumentId = {doc.DocumentId}"));
        Assert.Equal(
            [seed.BindingA, seed.BindingB],
            await IdsAsync($"SELECT Id FROM arc.CalcSnapshotBinding WHERE PeriodKey = {period} AND TableDefId = {doc.TableDefId} ORDER BY Id"));
    }

    private Task<int> DocCountAsync(int period, TestDocument doc)
        => ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CalculationResult WHERE PeriodKey = {period} AND DocumentId = {doc.DocumentId}");

    private async Task<List<int>> IdsAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    /// <summary>
    /// R4: a restored year follows the live bindings again, except its approved sheets: they take the bindings the archive kept.
    /// A set stored at the approval is not replaced, and a sheet that is not approved gets none.
    /// </summary>
    /// <remarks>Mutation: remove the block «R4» from <c>usp_RestoreYear</c> - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_restored_approved_month_keeps_the_bindings_of_the_archive()
    {
        var (doc, seed) = await ArrangeAsync(ApprovedPeriod);
        var (submitted, _) = await ArrangeAsync(ApprovedPeriod);
        await ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({doc.DocumentId}, {doc.SheetDefId}, {ApprovedPeriod}, 2, '2038-11-01'),
                   ({submitted.DocumentId}, {submitted.SheetDefId}, {ApprovedPeriod}, 1, NULL);
            """);
        var kept = await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM cfg.CalculationBinding WHERE IsActive = 1 AND TableDefId = {doc.TableDefId}");
        await ArchiveAsync(doc.ProjectId, ApprovedPeriod);
        await ExecuteAsync($"UPDATE cfg.CalculationBinding SET IsActive = 0, OutputCode = N'OUT_X' WHERE Id = {seed.BindingA};");

        await RestoreAsync(doc.ProjectId, ApprovedPeriod);

        Assert.Equal(
            "OUT_A",
            await ScalarAsync<string>($"""
                SELECT i.OutputCode FROM wf.ApprovalState a JOIN cfg.ApprovedBindingSetItem i ON i.SetId = a.ApprovedBindingSetId
                 WHERE a.DocumentId = {doc.DocumentId} AND i.BindingId = {seed.BindingA}
                """));
        Assert.Equal(kept, await ScalarAsync<int>($"""
            SELECT COUNT(*) FROM wf.ApprovalState a JOIN cfg.ApprovedBindingSetItem i ON i.SetId = a.ApprovedBindingSetId
             WHERE a.DocumentId = {doc.DocumentId}
            """));
        Assert.Equal(1, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM wf.ApprovalState WHERE DocumentId = {submitted.DocumentId} AND ApprovedBindingSetId IS NULL"));

        // The next archive and restore see the live binding switched off; the set of the approval stays.
        var set = await ScalarAsync<int>($"SELECT ApprovedBindingSetId FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}");
        await ArchiveAsync(doc.ProjectId, ApprovedPeriod);
        await RestoreAsync(doc.ProjectId, ApprovedPeriod);
        Assert.Equal(set, await ScalarAsync<int>($"SELECT ApprovedBindingSetId FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId}"));
    }

    /// <summary>
    /// A project of several years: one is in the archive while its documents move to a new version. The approval goes to the sheet of
    /// the new version, the archive's copy stays on the tables of the old one. The restored month then says "not known", never
    /// "approved without bindings", and the journal of the run says how many.
    /// </summary>
    /// <remarks>Mutation: drop the look at <c>arc.TableInstance</c> - an empty set is written, red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_restored_month_whose_copy_does_not_fit_stays_unknown_and_is_reported()
    {
        var (doc, _) = await ArrangeAsync(MovedPeriod);
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202601, rowCount: 1);
        await ArchiveAsync(doc.ProjectId, MovedPeriod);

        // The approval as the version migration leaves it: on a sheet the archived tables do not belong to.
        await ExecuteAsync($"""
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt)
            VALUES ({doc.DocumentId}, {other.SheetDefId}, {MovedPeriod}, 2, '2038-12-01');
            """);

        await RestoreAsync(doc.ProjectId, MovedPeriod);

        Assert.Equal(1, await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId} AND ApprovedBindingSetId IS NULL"));
        var (status, message) = await LastRunAsync(doc.ProjectId);
        Assert.Equal("Completed", status);
        Assert.Contains("without stored result bindings: 1.", message, StringComparison.Ordinal);
    }

    private async Task<(TestDocument Doc, CalcSnapshotSeed Seed)> ArrangeAsync(int period)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, period, period);
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: 2, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 10.5, 0, 0),
                   ({period}, {doc.RowIds[1]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, 20.25, 0, 0);
            """);
        var seed = await CalcSnapshotSeed.CreateAsync(sql, doc);
        return (doc, seed);
    }

    private async Task<System.Text.Json.Nodes.JsonObject> ReferenceEntryAsync(int period)
    {
        var json = await ScalarAsync<string>($"""
            SELECT TOP (1) ChecksumTargetJson FROM itg.ArchiveRun
             WHERE Direction = N'ToArchive' AND Status = N'Completed' AND FromPeriodKey <= {period} AND ToPeriodKey >= {period}
             ORDER BY StartedAt DESC, Id DESC
            """);
        var periods = System.Text.Json.Nodes.JsonNode.Parse(json)!["periods"]!.AsArray();
        return periods.Single(p => p!["p"]!.GetValue<int>() == period)!.AsObject();
    }

    private async Task<(string OutputCode, bool IsActive, bool IsSnapshot)> BindingAsync(int period, int bindingId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT OutputCode, IsActive, IsSnapshot FROM arc.v_CalcBindingEff WHERE PeriodKey = {period} AND Id = {bindingId}";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "прив'язки в arc.v_CalcBindingEff немає");
        var row = (reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2));
        Assert.False(await reader.ReadAsync(), "прив'язка в arc.v_CalcBindingEff двічі");
        return row;
    }

    private async Task<(string Status, string? Message)> LastRunAsync(int projectId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT TOP 1 Status, ErrorMessage FROM itg.ArchiveRun WHERE ProjectId = {projectId} ORDER BY StartedAt DESC, Id DESC";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    /// <summary>Архівація так, як її виконує система (див. <c>RestoreYearTests.ArchiveAsync</c>).</summary>
    private async Task ArchiveAsync(int projectId, int period)
    {
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {period});
            """);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
    }

    private Task RestoreAsync(int projectId, int period)
        => ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");

    private Task<int> CountAsync(string table, int period)
        => ScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE PeriodKey = {period}");

    /// <summary>Виконує скрипт із <c>Persistence/Sql</c> пакетами по <c>GO</c> (як <c>setup-dev-db.ps1</c>).</summary>
    private async Task RunScriptAsync(string fileName)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", fileName));
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatches.Split(script))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            command.CommandTimeout = 300;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Обчислені значення документа для тестів знімка (P4): методика з версією, дві прив'язки таблиці документа
/// (<c>OUT_A</c>, <c>OUT_B</c>), прогін <c>Current</c> із результатами 1.5 і 2.25 і замінений прогін із результатом 100.
/// </summary>
/// <param name="CurrentRunId">Прогін <c>Current</c>.</param>
/// <param name="OldRunId">Замінений прогін (у знімок не потрапляє).</param>
/// <param name="BindingA">Прив'язка <c>OUT_A</c>.</param>
/// <param name="BindingB">Прив'язка <c>OUT_B</c>.</param>
internal sealed record CalcSnapshotSeed(long CurrentRunId, long OldRunId, int BindingA, int BindingB)
{
    private static readonly DateTime Now = new(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);

    public static async Task<CalcSnapshotSeed> CreateAsync(SqlServerFixture sql, TestDocument doc)
    {
        await using var db = sql.CreateContext();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Snapshot" });
        var methodology = new Methodology(EcrCode.Create($"SNP{Guid.NewGuid():N}"[..16].ToUpperInvariant()), name);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        var bindingA = new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[1], methodology.Id, "OUT_A", "{}");
        var bindingB = new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[2], methodology.Id, "OUT_B", "{}");
        db.CalculationBindings.AddRange(bindingA, bindingB);

        var period = doc.PeriodKey.Value;
        var old = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, Now, doc.DocumentId);
        old.Complete("Succeeded", Now.AddMinutes(1), "{}", errorMessage: null);
        old.Supersede();
        db.CalculationRuns.Add(old);
        await db.SaveChangesAsync();

        var current = new CalculationRun(doc.ProjectId, period, triggeredByUserId: null, Now.AddMinutes(2), doc.DocumentId);
        current.Complete("Succeeded", Now.AddMinutes(3), "{}", errorMessage: null);
        current.MakeCurrent();
        db.CalculationRuns.Add(current);
        await db.SaveChangesAsync();

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        foreach (var (run, row, output, value) in new[]
                 {
                     (current.Id, "R1", "OUT_A", 1.5m),
                     (current.Id, "R2", "OUT_B", 2.25m),
                     (old.Id, "R1", "OUT_A", 100m),
                 })
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO calc.CalculationResult
                    (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run}, {version.Id}, {period}, {doc.DocumentId},
                        {row}, {output}, CAST({value} AS decimal(34,16)), {unit}, {doc.TableInstanceId})
                """);
        }

        return new CalcSnapshotSeed(current.Id, old.Id, bindingA.Id, bindingB.Id);
    }
}
