// tests/Ecr.Infrastructure.Tests/Persistence/PW02StreamWindowMigrationTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ project-window (план 12.12, етап 4a, M2 <c>PW02StreamWindow</c>): проєкт-джерело документів суб'єкта на рік
/// (перенесення чинного <c>SourceProjectId</c>), <c>StreamEnforcement = 0</c> на кожному проєкті, функція
/// <c>calc.fn_StreamOwner</c> (тотожна <see cref="StreamOwner.OwnerOf"/>) і звіт перед-перевірки
/// <c>tools/calc-streams/precheck-stream-enforcement.sql</c>.
/// </summary>
/// <remarks>
/// Своя база, зупинена на міграції перед PW02 (форма майданчика до оновлення), з даними. Мутації (локально): прибрати
/// перенесення в Up — червоне «джерело перенесено на рік проєкту»; <c>COALESCE(p.[Year], …)</c> → <c>p.[Year]</c> —
/// червоне падіння міграції (NULL у ключі) для проєкту без року; <c>COUNT(*) = 1</c> → <c>&gt;= 1</c> у функції — червона
/// тотожність із помічником на місяці з двома прив'язками.
/// </remarks>
[Collection("SqlServer")]
public sealed partial class PW02StreamWindowMigrationTests(SqlServerFixture sql)
{
    /// <summary>Остання міграція перед PW02.</summary>
    private const string BeforeMigration = "20261212161459_PW01ProjectWindow";

    /// <summary>Міграція під тестом (наступна за <see cref="BeforeMigration"/>).</summary>
    private static readonly string UnderTest = MigratedDatabaseCache.After<EcrDbContext>(BeforeMigration);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Up_переносить_джерело_на_рік_проєкту_нічого_не_вмикає_а_Down_і_повторний_Up_працюють_на_даних()
    {
        Assert.EndsWith("_PW02StreamWindow", UnderTest, StringComparison.Ordinal);

        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        await SeedAsync(cs, tag);

        await MigrateAsync(cs, UnderTest);

        // Перенесення: рік — з колонки проєкту, а де її немає — рік початку; суб'єкт без джерела запису не отримує.
        Assert.Equal(
            $"S1{tag}:2026:A{tag};S2{tag}:2027:B{tag}",
            await ScalarAsync<string>(cs, $"""
                SELECT STUFF((SELECT N';' + CONCAT(s.Code, N':', x.[Year], N':', p.Code)
                                FROM calc.CalcSubjectSourceProject AS x
                                JOIN calc.CalcSubject AS s ON s.Id = x.CalcSubjectId
                                JOIN doc.Project AS p ON p.Id = x.ProjectId
                               WHERE s.Code LIKE N'__{tag}'
                               ORDER BY s.Code FOR XML PATH(N'')), 1, 1, N'')
                """));

        // ✎ §7.7 «жодної зміни поведінки в день викочування»: після оновлення запуск (CalcSubjectStore.SourceProjectAsync —
        // єдине місце вибору проєкту-джерела) для року СВОГО проєкту бере той самий проєкт, що стояв у старій колонці.
        await using (var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(cs).Options))
        {
            var store = new CalcSubjectStore(db, NSubstitute.Substitute.For<ICalculationResultStore>());
            foreach (var (subject, year) in new[] { ($"S1{tag}", 2026), ($"S2{tag}", 2027) })
            {
                var legacy = await db.CalcSubjects.AsNoTracking().Where(x => x.Code == subject).Select(x => new { x.Id, x.SourceProjectId }).SingleAsync();
                var choice = await store.SourceProjectAsync(legacy.Id, year, CancellationToken.None);
                Assert.Equal((legacy.SourceProjectId, CalcSubjectSourceState.Found), (choice.ProjectId, choice.State));
            }
        }

        // Жодної зміни поведінки: стара колонка на місці й не змінена, правило вимкнене всюди, журнал повернення порожній,
        // фільтр об'єкта не зачеплено.
        Assert.Equal(2, await ScalarAsync<int>(cs, $"SELECT COUNT(*) FROM calc.CalcSubject WHERE Code LIKE N'__{tag}' AND SourceProjectId IS NOT NULL"));
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.Project WHERE StreamEnforcement <> 0"));
        Assert.Equal(1, await ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM calc.CalcSubjectPeriod WHERE ReopenedByUserId IS NULL AND ReopenedAt IS NULL AND ReopenReason IS NULL"));
        Assert.Equal(1, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM calc.CalcSubjectProjectFilter"));
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM calc.CalcSubjectIssue"));

        // Нові обмеження: рівень правил поза 0/1 і другий запис на той самий рік — відмова.
        Assert.Equal(547, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs,
            $"UPDATE doc.Project SET StreamEnforcement = 2 WHERE Code = N'A{tag}'"))).Number);
        Assert.Equal(2627, (await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(cs, $"""
            INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId)
            SELECT s.Id, 2026, s.SourceProjectId FROM calc.CalcSubject AS s WHERE s.Code = N'S1{tag}'
            """))).Number);

        // Down на базі з даними в НОВИХ об'єктах: журнал, розбіжність, увімкнене правило, запис джерела на інший рік.
        await ExecuteAsync(cs, $"""
            UPDATE doc.Project SET StreamEnforcement = 1 WHERE Code = N'A{tag}';
            UPDATE calc.CalcSubjectPeriod SET ReopenedByUserId = 1, ReopenedAt = SYSUTCDATETIME(), ReopenReason = N'перевірка';
            INSERT calc.CalcSubjectIssue (CalcSubjectId, PeriodKey, RowKey, Kind, DetectedAt)
            SELECT s.Id, 202601, N'k', N'SourceChangedAfterWindow', SYSUTCDATETIME() FROM calc.CalcSubject AS s WHERE s.Code = N'S1{tag}';
            INSERT calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId)
            SELECT s.Id, 2027, p.Id FROM calc.CalcSubject AS s CROSS JOIN doc.Project AS p WHERE s.Code = N'S1{tag}' AND p.Code = N'B{tag}';
            """);

        await MigrateAsync(cs, BeforeMigration);

        Assert.Equal(0, await ScalarAsync<int>(cs, """
            SELECT COUNT(*) FROM (VALUES (OBJECT_ID(N'calc.CalcSubjectSourceProject')), (OBJECT_ID(N'calc.CalcSubjectIssue')),
                                         (OBJECT_ID(N'calc.fn_StreamOwner'))) AS o (Id) WHERE o.Id IS NOT NULL
            """));
        Assert.Equal(0, await ScalarAsync<int>(cs, """
            SELECT COUNT(*) FROM sys.columns
             WHERE (object_id = OBJECT_ID(N'doc.Project') AND name = N'StreamEnforcement')
                OR (object_id = OBJECT_ID(N'calc.CalcSubjectPeriod') AND name IN (N'ReopenedByUserId', N'ReopenedAt', N'ReopenReason'))
            """));
        Assert.Equal(2, await ScalarAsync<int>(cs, $"SELECT COUNT(*) FROM calc.CalcSubject WHERE Code LIKE N'__{tag}' AND SourceProjectId IS NOT NULL"));
        Assert.Equal(1, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM calc.CalcSubjectProjectFilter"));

        // Повторний Up після відкату — той самий результат перенесення.
        await MigrateAsync(cs, UnderTest);
        Assert.Equal(2, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM calc.CalcSubjectSourceProject"));
        Assert.Equal(0, await ScalarAsync<int>(cs, "SELECT COUNT(*) FROM doc.Project WHERE StreamEnforcement <> 0"));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Функція_власника_тотожна_помічнику_а_звіт_перед_перевірки_називає_порушення_і_нічого_не_пише()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        await SeedAsync(cs, tag);
        await MigrateAsync(cs, UnderTest);

        // Прив'язки: S1 → A (2026) і B (2027) — сусідні роки; S2 → A (2026) і C (07.2026–06.2027) — перетин;
        // R1 (довідковий) → A і C — перетин дозволено.
        var links = new Dictionary<string, IReadOnlyList<CalcSubjectProjectLink>>(StringComparer.Ordinal);
        foreach (var stream in new[] { "S1", "S2", "R1", "S3" })
        {
            links[stream] = await LinksAsync(cs, stream + tag);
        }

        int[] keys = [202512, 202601, 202606, 202607, 202612, 202701, 202706, 202707, 202712, 202801, 202613, 0, -5];
        foreach (var (stream, streamLinks) in links)
        {
            foreach (var key in keys)
            {
                var expected = StreamOwner.OwnerOf(key, streamLinks);
                var actual = await ScalarAsync<int?>(cs,
                    $"SELECT calc.fn_StreamOwner((SELECT Id FROM calc.CalcSubject WHERE Code = N'{stream}{tag}'), {key})");
                Assert.True(expected == actual, $"{stream} {key}: помічник {expected?.ToString(CultureInfo.InvariantCulture) ?? "null"}, функція {actual?.ToString(CultureInfo.InvariantCulture) ?? "null"}");
            }
        }

        // Самі значення (не лише тотожність): межа року й перетин.
        var a = await ScalarAsync<int>(cs, $"SELECT Id FROM doc.Project WHERE Code = N'A{tag}'");
        var b = await ScalarAsync<int>(cs, $"SELECT Id FROM doc.Project WHERE Code = N'B{tag}'");
        Assert.Equal(a, StreamOwner.OwnerOf(202612, links["S1"]));
        Assert.Equal(b, StreamOwner.OwnerOf(202701, links["S1"]));
        Assert.Equal(a, StreamOwner.OwnerOf(202606, links["S2"]));
        Assert.Null(StreamOwner.OwnerOf(202607, links["S2"]));
        Assert.Null(StreamOwner.OwnerOf(202606, links["S3"]));
        Assert.Null(await ScalarAsync<int?>(cs, "SELECT calc.fn_StreamOwner(NULL, 202606)"));
        Assert.Null(await ScalarAsync<int?>(cs, "SELECT calc.fn_StreamOwner(2147483000, NULL)"));

        // Звіт: рядки потоку в місяці з власником (S1, 202606), без прив'язки (S1, 202801) і з двома (S2, 202609).
        await ExecuteAsync(cs, $"""
            INSERT calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, SourceTime, PeriodKey, ValuesJson, ValuesHash, SyncedAt)
            SELECT s.Id, v.RowKey, v.RowKey, v.SourceTime, v.PeriodKey, N'[]', 'h', SYSUTCDATETIME()
              FROM (VALUES (N'S1{tag}', N'r1', CAST('2026-06-10' AS datetime2(3)), 202606),
                           (N'S1{tag}', N'r2', CAST('2028-01-10' AS datetime2(3)), 202801),
                           (N'S2{tag}', N'r3', CAST('2026-09-10' AS datetime2(3)), 202609),
                           (N'S2{tag}', N'r4', CAST('2026-09-11' AS datetime2(3)), 202609)) AS v (Code, RowKey, SourceTime, PeriodKey)
              JOIN calc.CalcSubject AS s ON s.Code = v.Code;
            """);

        var script = await File.ReadAllTextAsync(ScriptPath());
        var before = await ChecksumAsync(cs);
        var sets = await ReadSetsAsync(cs, script);
        Assert.Equal(before, await ChecksumAsync(cs));
        Assert.Equal(4, sets.Count);

        // 1. Порушення: лише S2 (A × C, перетин дат); довідковий R1 з тією самою парою — ні; S1 (сусідні роки) — ні.
        var violation = Assert.Single(sets[0]);
        Assert.Equal(
            ($"S2{tag}", "DatesOverlap", $"A{tag}", $"C{tag}"),
            (violation["StreamCode"], violation["Violation"], violation["ProjectA"], violation["ProjectB"]));

        // 2. Проєкти: A і C мають по одному порушенню, B — чистий.
        Assert.Equal(
            $"A{tag}:1;B{tag}:0;C{tag}:1",
            string.Join(';', sets[1].Select(r => $"{r["ProjectCode"]}:{r["Violations"]}")));

        // 3. Заповнений фільтр об'єкта (13-A).
        var filter = Assert.Single(sets[2]);
        Assert.Equal(($"S1{tag}", $"A{tag}", "Unit"), (filter["StreamCode"], filter["ProjectCode"], filter["Column"]));

        // 4. Місяці з рядками без єдиного власника: без прив'язки (0 проєктів) і з двома.
        Assert.Equal(
            $"S1{tag}:202801:1:0;S2{tag}:202609:2:2",
            string.Join(';', sets[3].Select(r => $"{r["StreamCode"]}:{r["PeriodKey"]}:{r["Rows"]}:{r["CoveringProjects"]}")));

        // Сховище віддає правилу запису потоку дати, пояс і рівень правил проєктів (типово вимкнено; увімкнено — лише A).
        await ExecuteAsync(cs, $"UPDATE doc.Project SET StreamEnforcement = 1 WHERE Code = N'A{tag}'");
        await using (var db = CreateContext(cs))
        {
            var bound = await new CalcSubjectStreamAdminStore(db, null!).BindingProjectsAsync([b, a, 2147483000], default);
            Assert.Equal(
                [
                    new StreamBindingProject(a, $"A{tag}", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", true),
                    new StreamBindingProject(b, $"B{tag}", new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), "Asia/Atyrau", false),
                ],
                bound);

            // ✎ етап 4b: синхронізація бачить рівень правил проєкту на прив'язці потоку.
            var s1 = await ScalarAsync<int>(cs, $"SELECT Id FROM calc.CalcSubject WHERE Code = N'S1{tag}'");
            var synced = await new CalcSubjectSyncStore(db, null!).ProjectsAsync(s1, default);
            Assert.Equal([(a, true), (b, false)], synced.Select(l => (l.ProjectId, l.Enforced)));
        }

        // ✎ етап 4c: архів (або «архівується») і кінець вікна проєкту на прив'язці; кінець вікна — лише під новими правилами.
        await ExecuteAsync(cs, $"UPDATE doc.Project SET IsArchiving = 1 WHERE Code = N'B{tag}'");
        await using (var db = CreateContext(cs))
        {
            var s1 = await ScalarAsync<int>(cs, $"SELECT Id FROM calc.CalcSubject WHERE Code = N'S1{tag}'");
            var synced = await new CalcSubjectSyncStore(db, null!).ProjectsAsync(s1, default);
            Assert.Equal(
                [(a, false, (DateTime?)new DateTime(2026, 12, 31, 19, 0, 0, DateTimeKind.Utc).AddDays(Ecr.Application.Ports.ProjectWindowSettings.DefaultOffsetDays)), (b, true, null)],
                synced.Select(l => (l.ProjectId, l.Archived, l.WindowEndsAtUtc)));
        }

        // Після зміни пояса проєкту B та сама пара S1 (A × B) стає порушенням «різні пояси».
        await ExecuteAsync(cs, $"UPDATE doc.Project SET TimeZoneId = N'Europe/Kyiv' WHERE Code = N'B{tag}'");
        var zones = (await ReadSetsAsync(cs, script))[0];
        Assert.Contains(zones, r => (string)r["StreamCode"]! == $"S1{tag}" && (string)r["Violation"]! == "TimeZonesDiffer");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "project-window")]
    public void Звіт_перед_перевірки_лише_читає()
    {
        var code = string.Join('\n', File.ReadAllLines(ScriptPath()).Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));

        Assert.DoesNotMatch(WriteStatement(), code);
        Assert.Contains("calc.fn_StreamOwner", code, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ етап 4b (§7.2): звіт <c>precheck-stream-period-keys.sql</c> називає рядки, чий збережений місяць не дорівнює місяцю
    /// місцевого початку події (колонка діапазону у значеннях рядка), рядки без початку — окремо, і нічого не пише.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): порівнювати з місяцем <c>SourceTime</c> (UTC) замість місцевого початку зі значень — r2 перестає
    /// бути зсувом, червоне; прибрати <c>ISJSON</c> — звіт падає на рядку з непридатним JSON.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Звіт_місяців_рядків_називає_зсуви_за_місцевим_початком_події_і_нічого_не_пише()
    {
        await using var database = await OwnDatabaseBeforeMigrationAsync();
        var cs = database.ConnectionString;
        var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        await SeedAsync(cs, tag);
        await MigrateAsync(cs, UnderTest);

        // S1 (A 2026, B 2027): колонка діапазону типова (StartTime), колонка дати — Day. R1: колонка діапазону — Time.
        //   r1 — початок і місяць збігаються; r2 — початок 31.12.2026 23:30 місцевого, збережено в січні 2027 (колонка дати);
        //   r3 — такий самий зсув (разом із r2 — один рядок набору 2); r4 — у значеннях немає початку; r5 — JSON непридатний;
        //   r6 (R1) — власна колонка діапазону, іншим регістром; початок у червні, збережено в липні.
        await ExecuteAsync(cs, $$$"""
            UPDATE calc.CalcSubject SET DateColumn = N'Day' WHERE Code = N'S1{{{tag}}}';
            UPDATE calc.CalcSubject SET RangeColumn = N'Time' WHERE Code = N'R1{{{tag}}}';
            UPDATE doc.Project SET StreamEnforcement = 1 WHERE Code = N'A{{{tag}}}';
            INSERT calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows)
            SELECT Id, 202701, 1, 0, 0 FROM calc.CalcSubject WHERE Code = N'S1{{{tag}}}';
            INSERT calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, SourceTime, PeriodKey, ValuesJson, ValuesHash, SyncedAt)
            SELECT s.Id, v.RowKey, v.RowKey, v.SourceTime, v.PeriodKey, v.ValuesJson, 'h', SYSUTCDATETIME()
              FROM (VALUES
                (N'S1{{{tag}}}', N'r1', CAST('2026-06-10T05:00:00' AS datetime2(3)), 202606, N'{"EFID":"r1","StartTime":{"$date":"2026-06-10T10:00:00.000"},"Day":{"$date":"2026-06-10T00:00:00.000"}}'),
                (N'S1{{{tag}}}', N'r2', CAST('2026-12-31T18:30:00' AS datetime2(3)), 202701, N'{"EFID":"r2","StartTime":{"$date":"2026-12-31T23:30:00.000"},"Day":{"$date":"2027-01-01T00:00:00.000"}}'),
                (N'S1{{{tag}}}', N'r3', CAST('2026-12-31T18:45:00' AS datetime2(3)), 202701, N'{"EFID":"r3","StartTime":{"$date":"2026-12-31T23:45:00.000"},"Day":{"$date":"2027-01-01T00:00:00.000"}}'),
                (N'S1{{{tag}}}', N'r4', CAST('2026-06-11T05:00:00' AS datetime2(3)), 202606, N'{"EFID":"r4","StartTime":"not a date"}'),
                (N'S1{{{tag}}}', N'r5', CAST('2026-06-12T05:00:00' AS datetime2(3)), 202606, N'not json'),
                (N'R1{{{tag}}}', N'r6', CAST('2026-06-30T20:00:00' AS datetime2(3)), 202607, N'{"EFID":"r6","StartTime":{"$date":"2026-09-09T00:00:00.000"},"time":{"$date":"2026-06-30T23:00:00.000"}}')
              ) AS v (Code, RowKey, SourceTime, PeriodKey, ValuesJson)
              JOIN calc.CalcSubject AS s ON s.Code = v.Code;
            """);

        var path = ScriptPath("precheck-stream-period-keys.sql");
        var script = await File.ReadAllTextAsync(path);
        var before = await ChecksumAsync(cs);
        var sets = await ReadSetsAsync(cs, script);
        Assert.Equal(before, await ChecksumAsync(cs));
        Assert.Equal(2, sets.Count);

        // 1. Потоки з рядками: R1 — 1 рядок, 1 зсув; S1 — 5 рядків, 2 зсуви, 2 без початку; під новими правилами — проєкт A.
        Assert.Equal(
            $"R1{tag}:Time:1:1:0:1;S1{tag}:StartTime:5:2:2:1",
            string.Join(';', sets[0].Select(r => $"{r["StreamCode"]}:{r["RangeColumn"]}:{r["Rows"]}:{r["ShiftedRows"]}:{r["RowsWithoutStart"]}:{r["EnforcedProjects"]}")));

        // 2. Зсуви: R1 липень → червень (місяць із двома прив'язками A і C з липня — власника немає; червень — A);
        //    S1 січень 2027 (погоджений, власник B) → грудень 2026 (не рахувався, власник A — під новими правилами).
        Assert.Equal(2, sets[1].Count);
        var (r1, s1) = (sets[1][0], sets[1][1]);
        Assert.Equal(
            ($"R1{tag}", 202607, 202606, 1, null, $"A{tag}"),
            (r1["StreamCode"], r1["PeriodKey"], r1["StartPeriodKey"], r1["Rows"], r1["PeriodOwner"], r1["StartPeriodOwner"]));
        Assert.Equal(
            ($"S1{tag}", 202701, 202612, 2, $"B{tag}", $"A{tag}", (byte)1),
            (s1["StreamCode"], s1["PeriodKey"], s1["StartPeriodKey"], s1["Rows"], s1["PeriodOwner"], s1["StartPeriodOwner"], s1["StartPeriodOwnerEnforcement"]));
        Assert.NotNull(s1["PeriodStatus"]);
        Assert.Null(s1["StartPeriodStatus"]);

        // Лише читання — той самий сторож, що й для звіту правила прив'язок.
        var code = string.Join('\n', (await File.ReadAllLinesAsync(path)).Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        Assert.DoesNotMatch(WriteStatement(), code);
    }

    /// <summary>
    /// Дані майданчика до оновлення: проєкти A (2026, рік у колонці), B (2027, рік NULL), C (07.2026–06.2027, рік NULL);
    /// суб'єкти S1 (джерело A), S2 (джерело B), S3 (без джерела й без прив'язок), R1 (довідковий потік); прив'язки, фільтр,
    /// погоджений місяць.
    /// </summary>
    private static Task SeedAsync(string cs, string tag)
        => ExecuteAsync(cs, $$"""
            ALTER TABLE doc.Project NOCHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalcSubject NOCHECK CONSTRAINT ALL;
            ALTER TABLE calc.CalcSubjectMethodologyRule NOCHECK CONSTRAINT ALL;
            DECLARE @a int, @b int, @c int, @s1 int, @s2 int, @s3 int, @r1 int;
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, [Year])
            VALUES (N'A{{tag}}', N'{"en":"A"}', '2026-01-01', '2026-12-31', 0, 1, 1, 1, N'Asia/Atyrau', 2026); SET @a = SCOPE_IDENTITY();
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, [Year])
            VALUES (N'B{{tag}}', N'{"en":"B"}', '2027-01-01', '2027-12-31', 0, 1, 1, 1, N'Asia/Atyrau', NULL); SET @b = SCOPE_IDENTITY();
            INSERT doc.Project (Code, NameL10n, PeriodStart, PeriodEnd, PeriodKind, PeriodPolicyId, Status, TemplateVersionId, TimeZoneId, [Year])
            VALUES (N'C{{tag}}', N'{"en":"C"}', '2026-07-01', '2027-06-30', 0, 1, 1, 1, N'Asia/Atyrau', NULL); SET @c = SCOPE_IDENTITY();

            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'S1{{tag}}', N'S1', 1, N'', N'EFID', 1, 1, @a, 1, N'EFID'); SET @s1 = SCOPE_IDENTITY();
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'S2{{tag}}', N'S2', 1, N'', N'EFID', NULL, 1, @b, 1, N'EFID'); SET @s2 = SCOPE_IDENTITY();
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'S3{{tag}}', N'S3', 1, N'', N'EFID', 1, 1, NULL, 1, N'EFID'); SET @s3 = SCOPE_IDENTITY();
            INSERT calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, MethodologyId, Grain, SourceProjectId, SourceEntityId, EventIdColumn)
            VALUES (N'R1{{tag}}', N'R1', 1, N'', N'EFID', NULL, 1, NULL, 1, N'EFID'); SET @r1 = SCOPE_IDENTITY();

            -- S2 без методології потоку, але з методологією в правилі рядка — НЕ довідковий.
            INSERT calc.CalcSubjectMethodologyRule (CalcSubjectId, Ordinal, [Column], Op, Value, MethodologyId) VALUES (@s2, 0, N'EFID', 5, NULL, 1);

            INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays)
            VALUES (@s1, @a, 0, 0), (@s1, @b, 0, 0), (@s2, @a, 0, 0), (@s2, @c, 0, 0), (@r1, @a, 0, 0), (@r1, @c, 0, 0);
            INSERT calc.CalcSubjectProjectFilter (CalcSubjectId, ProjectId, Ordinal, [Column], Op, Value) VALUES (@s1, @a, 0, N'Unit', 1, N'U1');
            INSERT calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, SourceRows, ResultRows) VALUES (@s1, 202601, 0, 0, 0);
            """);

    private static async Task<IReadOnlyList<CalcSubjectProjectLink>> LinksAsync(string cs, string streamCode)
    {
        var rows = await ReadSetsAsync(cs, $"""
            SELECT p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId
              FROM calc.CalcSubjectProject AS l
              JOIN calc.CalcSubject AS s ON s.Id = l.CalcSubjectId
              JOIN doc.Project AS p ON p.Id = l.ProjectId
             WHERE s.Code = N'{streamCode}' ORDER BY p.Id
            """);
        return [.. rows[0].Select(r => new CalcSubjectProjectLink(
            (int)r["Id"]!, (string)r["Code"]!, DateOnly.FromDateTime((DateTime)r["PeriodStart"]!), DateOnly.FromDateTime((DateTime)r["PeriodEnd"]!),
            (string)r["TimeZoneId"]!, 45, 0, 0, []))];
    }

    /// <summary>Контрольна сума таблиць, які читає звіт: звіт нічого не змінив.</summary>
    private static Task<string> ChecksumAsync(string cs)
        => ScalarAsync<string>(cs, """
            SELECT CONCAT(
                (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM doc.Project), N'/',
                (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(Id, Code, MethodologyId, SourceProjectId, IsActive)) FROM calc.CalcSubject), N'/',
                (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM calc.CalcSubjectProject), N'/',
                (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM calc.CalcSubjectProjectFilter), N'/',
                (SELECT COUNT(*) FROM calc.CalcSubjectSourceRow), N'/',
                (SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0), N'/',
                (SELECT COUNT(*) FROM tempdb.sys.tables WHERE name LIKE N'#%' AND object_id = OBJECT_ID(N'tempdb..' + name)))
            """);

    private static string ScriptPath(string file = "precheck-stream-enforcement.sql")
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(
            directory?.FullName ?? throw new InvalidOperationException("Немає Ecr.sln."), "tools", "calc-streams", file);
    }

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|DROP|ALTER|CREATE|EXEC|EXECUTE|INTO)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WriteStatement();

    /// <summary>Своя база (з видаленням у кінці), зупинена на міграції перед PW02.</summary>
    private async Task<OwnDatabase> OwnDatabaseBeforeMigrationAsync()
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var name = builder.InitialCatalog + "_PW02" + Guid.NewGuid().ToString("N")[..6];

        await ExecuteAsync(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString,
            $"""
            IF DB_ID(N'{name}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{name}];
            END
            CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)} COLLATE Latin1_General_100_CI_AS_SC;
            """);

        builder.InitialCatalog = name;
        var database = new OwnDatabase(builder.ConnectionString, name, sql.ConnectionString);
        await MigrateAsync(database.ConnectionString, BeforeMigration);
        return database;
    }

    /// <summary>Своя база тесту; <c>DisposeAsync</c> її знищує.</summary>
    private sealed class OwnDatabase(string connectionString, string name, string serverConnectionString) : IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;

        public async ValueTask DisposeAsync()
        {
            SqlConnection.ClearAllPools();
            await ExecuteAsync(
                new SqlConnectionStringBuilder(serverConnectionString) { InitialCatalog = "master" }.ConnectionString,
                $"""
                IF DB_ID(N'{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{name}];
                END
                """);
        }
    }

    private static async Task MigrateAsync(string connectionString, string? target = null)
    {
        await using var db = CreateContext(connectionString);
        await MigratedDatabaseCache.MigrateAsync(db, target);
    }

    private static EcrDbContext CreateContext(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))
            .Options);

    private static async Task ExecuteAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<List<Dictionary<string, object?>>>> ReadSetsAsync(string connectionString, string text)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await using var reader = await command.ExecuteReaderAsync();
        var sets = new List<List<Dictionary<string, object?>>>();
        do
        {
            var rows = new List<Dictionary<string, object?>>();
            while (await reader.ReadAsync())
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            sets.Add(rows);
        }
        while (await reader.NextResultAsync());

        return sets;
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string query)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        command.CommandTimeout = 300;
        var result = await command.ExecuteScalarAsync();

        if (result is null or DBNull)
        {
            return default!;
        }

        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(result, target, CultureInfo.InvariantCulture);
    }
}
