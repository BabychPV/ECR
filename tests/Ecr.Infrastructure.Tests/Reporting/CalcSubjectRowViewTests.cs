// tests/Ecr.Infrastructure.Tests/Reporting/CalcSubjectRowViewTests.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.ReportDatasets;
using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>
/// calc-pi-2b (integ-calc-pi-2 AC-3, AC-4, AC-L): <c>rpt.v_CalcSubjectRow</c> зіставляє рядок потоку з дозволом ЛИШЕ правилами
/// потоку (<c>calc.CalcSubjectPermitRule</c>: перше за порядком, що збіглося → поле-прапорець → вікно
/// <c>rpt.fn_PermitWindows</c>), а <c>rpt.usp_GenerateCalcSubjectViews</c> будує <c>rpt.cs_&lt;Code&gt;</c> строго за
/// <c>calc.CalcSubjectViewColumn</c> + службові колонки; довідковий потік (без методології) теж має свою вʼюху.
/// </summary>
/// <remarks>
/// ⚠ Свої тип дозволу, прапорці (<c>F_A</c>, <c>F_B</c>) і код потоку на прогін — спільна тестова база не підмішує чужих.
/// Мутації (докази): (1) у <c>v_CalcSubjectRow</c> правило <c>ORDER BY x.Ordinal DESC</c> — червоніє «перше правило»
/// (рядок A-17 іде за F_B → Unknown); (2) прибрати <c>UPPER</c>/<c>LTRIM(RTRIM</c> в Equals — червоніє « d-1 »; (3) у
/// процедурі не відкидати колонку з невідомим джерелом — вʼюха не збирається (Failed) і червоніє «строго за переліком».
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CalcSubjectRowViewTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private static readonly DateTime Now = new(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-3")]
    public async Task Рядок_зіставляється_першим_правилом_потоку_а_без_збігу_чи_поза_вікном_Unknown_permit()
    {
        var kit = await ArrangeAsync(withMethodology: true);

        var rows = await RowsAsync(kit.SubjectId);

        // r1 «A-17»: обидва правила збігаються (StartsWith a, Contains -1) — перше за порядком (F_A) → PA.
        Assert.Equal(($"PA {_tag}", "F_A", false), rows["r1"]);

        // r2 « d-1 »: StartsWith після обрізання зліва НЕ «a», Contains «-1» → F_B → PB (квітень у [березень, червень)).
        Assert.Equal(($"PB {_tag}", "F_B", false), rows["r2"]);

        // r3 «Z»: жодне правило → Unknown permit, рядок не губиться.
        Assert.Equal(("Unknown permit", null, true), rows["r3"]);

        // r4 «A-1» 2025-06: правило F_A, але до початку PA → Unknown; r5 «d-1» липень: F_B, а PB скінчився → Unknown (не F_A).
        Assert.Equal(("Unknown permit", "F_A", true), rows["r4"]);
        Assert.Equal(("Unknown permit", "F_B", true), rows["r5"]);

        // r6 «A-1» 10.04: перше правило (F_A) збіглося, але дозвіл PA скінчився 15.03 — «Unknown permit» з F_A, хоч друге правило
        // (F_B, PB діє у квітні) дало б дозвіл: правило обирає прапорець, наступні правила не пробуються (як RuleMatcher).
        Assert.Equal(("Unknown permit", "F_A", true), rows["r6"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Вʼюха_потоку_строго_за_переліком_колонок_із_виходами_поточного_прогону_і_перегенерується()
    {
        var kit = await ArrangeAsync(withMethodology: true);

        var results = await GenerateAsync(kit.SubjectId);
        Assert.Contains(results, r => r.Action == "Created" && r.ViewName == kit.ViewName);
        Assert.Contains(results, r => r.Action == "Warning" && r.Message!.Contains("Bogus", StringComparison.Ordinal));

        var (columns, data) = await ReadViewAsync(kit.ViewName);
        Assert.Equal(
            ["_RowKey", "_PeriodKey", "_PeriodStatus", "_PermitId", "ProjectId", "ProjectCode",
             "Location", "Volume", "StartAt", "Y_out", "Permit", "RowDateCol", "_OutdatedReason"],
            columns);

        var r1 = data["r1"];
        Assert.Equal(202602, r1["_PeriodKey"]);
        Assert.Equal("Open", r1["_PeriodStatus"]);
        Assert.Equal(kit.PermitA, Convert.ToInt64(r1["_PermitId"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DBNull.Value, r1["ProjectId"]);   // потік без проєктів — старі правила: проєкт порожній (✎ 4d: від власника — лише під новими)
        Assert.Equal("A-17", r1["Location"]);
        Assert.Equal(12.5m, (decimal)r1["Volume"]);
        Assert.Equal(new DateTime(2026, 2, 10, 6, 30, 0), r1["StartAt"]);
        Assert.Equal(4.5m, (decimal)r1["Y_out"]);   // поточний прогін, не замінений (99)
        Assert.Equal($"PA {_tag}", r1["Permit"]);
        Assert.Equal(DBNull.Value, data["r3"]["_PermitId"]);
        Assert.Equal(DBNull.Value, data["r2"]["Y_out"]);   // результату рядка немає

        // Перегенерація після зміни конфігурації: прихована колонка зникає з вʼюхи.
        await using (var db = Context())
        {
            await db.CalcSubjectViewColumns.Where(c => c.CalcSubjectId == kit.SubjectId && c.ColumnName == "Volume").ExecuteDeleteAsync();
        }

        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created");
        Assert.DoesNotContain("Volume", (await ReadViewAsync(kit.ViewName)).Columns);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Лічильники_дозволу_для_ланцюга_потоку_і_наявна_вʼюха()
    {
        var kit = await ArrangeAsync(withMethodology: true);

        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created");
        var (_, data) = await ReadViewAsync(kit.ViewName);
        Assert.Equal(6, data.Count);

        await using var db = Context();
        var counts = await new CalcSubjectViewGenerator(db).PermitCountsAsync(kit.SubjectId, default);
        Assert.Equal(
            new Application.Ports.CalcSubjectPermitCount[] { new(null, 0, 1), new("F_A", 1, 2), new("F_B", 1, 1) },
            counts.OrderBy(c => c.PermitFlagField, StringComparer.Ordinal).ToList());
        Assert.Equal(kit.ViewName, await new CalcSubjectViewGenerator(db).ExistingViewAsync(kit.SubjectId, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Вʼюха_потоку_на_20_тисячах_рядків_читається_в_межах_бюджету()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = """
                WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b)
                INSERT INTO calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, SourceTime, PeriodKey, RowDate, ModifiedAt, ValuesJson, ValuesHash, SyncedAt)
                SELECT @id, CONCAT(N'p', n.i), CONCAT(N'p', n.i), DATEADD(MINUTE, n.i * 20, '2026-01-01'),
                       YEAR(DATEADD(MINUTE, n.i * 20, '2026-01-01')) * 100 + MONTH(DATEADD(MINUTE, n.i * 20, '2026-01-01')), NULL, NULL,
                       CONCAT(N'{"EventId":"p', n.i, N'","Loc":"', CASE n.i % 3 WHEN 0 THEN N'A-' WHEN 1 THEN N'd-1' ELSE N'Z' END,
                              N'","Vol":', n.i % 97, N'.5}'),
                       0x00, SYSUTCDATETIME()
                  FROM n;
                """;
            command.Parameters.AddWithValue("@id", kit.SubjectId);
            await command.ExecuteNonQueryAsync();
        }

        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            command.CommandText = $"SELECT COUNT(*), COUNT(_PermitId), SUM(Volume) FROM rpt.[{kit.ViewName}]";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(20006, reader.GetInt32(0));
            Assert.True(reader.GetInt32(1) > 0);
        }

        watch.Stop();
        output.WriteLine($"rpt.{kit.ViewName}: 20006 rows read in {watch.ElapsedMilliseconds} ms");

        // Бюджет із запасом (вимір на локальному SSD — у картці): сторож від повернення до перерахунку вікон на кожен рядок.
        Assert.True(watch.ElapsedMilliseconds < 15000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Зміна_коду_прибирає_стару_вʼюху_а_повний_прогін_не_чіпає_чужих_cs()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created");
        var foreign = $"cs_FOREIGN_{_tag}";
        await ExecAsync($"CREATE VIEW rpt.[{foreign}] AS SELECT 1 AS X;");
        try
        {
            var renamed = $"CSR_{_tag}";
            await ExecAsync($"UPDATE calc.CalcSubject SET Code = N'{renamed}' WHERE Id = {kit.SubjectId};");
            var results = await GenerateAsync(kit.SubjectId);

            Assert.Contains(results, r => r.Action == "Dropped" && r.ViewName == kit.ViewName);
            Assert.Contains(results, r => r.Action == "Created" && r.ViewName == "cs_" + renamed);
            Assert.False(await ViewExistsAsync(kit.ViewName));

            // Повний прогін: чужу (не згенеровану) вʼюху rpt.cs_* не прибирає.
            var all = await GenerateAsync(null);
            Assert.DoesNotContain(all, r => r.ViewName == foreign);
            Assert.True(await ViewExistsAsync(foreign));
            Assert.True(await ViewExistsAsync("cs_" + renamed));

            // Ім'я, зайняте чужою вʼюхою, не перезаписується.
            await ExecAsync($"UPDATE calc.CalcSubject SET Code = N'FOREIGN_{_tag}' WHERE Id = {kit.SubjectId};");
            Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Failed" && r.ViewName == foreign);
            Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[{foreign}] WHERE X = 1"));
        }
        finally
        {
            // Чужа вʼюха без пари проєкту — навмисна; у спільній базі колекції її бачить сторож RptProjectFieldTests
            // (кожна rpt.cs_* має ProjectId/ProjectCode), тож тест прибирає її після себе.
            await ExecAsync($"DROP VIEW IF EXISTS rpt.[{foreign}];");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Код_і_імʼя_колонки_з_дужкою_й_апострофом_і_читання_ролі_rpt_reader()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        var code = $"CSQ]'{_tag}";
        await ExecAsync($"""
            UPDATE calc.CalcSubject SET Code = N'{code.Replace("'", "''", StringComparison.Ordinal)}' WHERE Id = {kit.SubjectId};
            UPDATE calc.CalcSubjectViewColumn SET ColumnName = N'Vol]''x', SourceName = N'Vol' WHERE CalcSubjectId = {kit.SubjectId} AND ColumnName = N'Volume';
            """);
        var view = $"cs_CSQ__{_tag}";   // rpt.fn_SafeViewName: ] і ' → _
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == view);
        var quoted = "rpt.[" + view.Replace("]", "]]", StringComparison.Ordinal) + "]";
        Assert.Equal(6, await CountAsync($"SELECT COUNT(*) FROM {quoted} WHERE [Vol]]'x] = 12.5"));

        // SSRS (rpt_reader) читає згенеровану вʼюху ланцюгом власності, без прав на calc.*.
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "IF USER_ID(N'rpt_probe') IS NULL CREATE USER rpt_probe WITHOUT LOGIN; ALTER ROLE rpt_reader ADD MEMBER rpt_probe; EXECUTE AS USER = N'rpt_probe';";
            await setup.ExecuteNonQueryAsync();
        }

        try
        {
            await using var read = connection.CreateCommand();
            read.CommandText = $"SELECT COUNT(*) FROM {quoted}; ";
            Assert.Equal(6, (int)(await read.ExecuteScalarAsync())!);
            read.CommandText = $"SELECT COUNT(*) FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {kit.SubjectId};";
            Assert.Equal(6, (int)(await read.ExecuteScalarAsync())!);
            read.CommandText = "SELECT COUNT(*) FROM calc.CalcSubjectSourceRow;";
            var denied = await Assert.ThrowsAsync<SqlException>(() => read.ExecuteScalarAsync());
            Assert.Equal(229, denied.Number);
        }
        finally
        {
            await using var revert = connection.CreateCommand();
            revert.CommandText = "REVERT;";
            await revert.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Імʼя_вʼюхи_коду_FLARE_300_за_rpt_fn_SafeViewName_як_шукає_PR3()
    {
        // Контракт із PR-3 (#1113): вʼюха потоку = rpt.fn_SafeViewName(N'cs_' + Code); код із дефісом → «cs_FLARE_300».
        var kit = await ArrangeAsync(withMethodology: true);
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == kit.ViewName);
        await ExecAsync($"""
            UPDATE calc.CalcSubject SET Code = CONCAT(Code, N'-old-', N'{_tag}') WHERE Code = N'FLARE-300' AND Id <> {kit.SubjectId};
            IF OBJECT_ID(N'rpt.cs_FLARE_300', N'V') IS NOT NULL EXEC rpt.usp_GenerateCalcSubjectViews;
            UPDATE calc.CalcSubject SET Code = N'FLARE-300' WHERE Id = {kit.SubjectId};
            """);

        var results = await GenerateAsync(kit.SubjectId);
        Assert.Contains(results, r => r.Action == "Created" && r.ViewName == "cs_FLARE_300");
        Assert.Contains(results, r => r.Action == "Dropped" && r.ViewName == kit.ViewName);
        Assert.Equal(6, await CountAsync("SELECT COUNT(*) FROM rpt.cs_FLARE_300"));
        await using (var db = Context())
        {
            Assert.Equal("cs_FLARE_300", await new CalcSubjectViewGenerator(db).ExistingViewAsync(kit.SubjectId, default));
        }

        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM sys.views WHERE schema_id = SCHEMA_ID(N'rpt') AND name = rpt.fn_SafeViewName(N'cs_FLARE-300')"));

        // Звільнити код для наступних прогонів у спільній тестовій базі.
        await ExecAsync($"UPDATE calc.CalcSubject SET Code = N'CSF_{_tag}' WHERE Id = {kit.SubjectId};");
        await GenerateAsync(kit.SubjectId);
    }

    /// <summary>
    /// ✎ огляд #1112 №4: дата зіставлення дозволу — МІСЦЕВИЙ день рядка (<c>LocalDate</c>, пише синк у поясі проєкту), а не
    /// UTC-дата: подія 31.03 20:00 UTC у поясі UTC+5 — це 01.04, і дозвіл, що діяв до 31.03 включно, її вже не покриває.
    /// Рядок, записаний до колонки (LocalDate NULL), зіставляється як раніше — за UTC-датою.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-3")]
    public async Task Дозвіл_зіставляється_за_місцевим_днем_рядка_31_03_20_00_UTC_у_UTC_плюс_5_це_квітень()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        await ExecAsync($"UPDATE dic.RegistryEntry SET ValidTo = '2026-04-01' WHERE Id = {kit.PermitA};");   // PA діє до 31.03 включно
        var utc = new DateTime(2026, 3, 31, 20, 0, 0, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.CreateCustomTimeZone("UTC+5", TimeSpan.FromHours(5), "UTC+5", "UTC+5"));
        Assert.Equal(new DateTime(2026, 4, 1), local.Date);
        await using (var db = Context())
        {
            foreach (var (key, day) in new[] { ("loc", (DateTime?)local), ("utc", null) })
            {
                var row = new CalcSubjectSourceRow(kit.SubjectId, key);
                var json = CalcSubjectValues.ToJson([new("EventId", key), new("Loc", "A-31"), new("Vol", 1m), new("Start", utc)]);
                row.Set(key, utc, day is null ? 202603 : 202604, null, null, json, CalcSubjectValues.Hash(json), Now, day);
                db.CalcSubjectSourceRows.Add(row);
            }

            await db.SaveChangesAsync();
        }

        var rows = await RowsAsync(kit.SubjectId);
        Assert.Equal(("Unknown permit", "F_A", true), rows["loc"]);   // 01.04 місцевого — поза PA
        Assert.NotEqual("Unknown permit", rows["utc"].Item1);          // без LocalDate — UTC-дата 31.03, PA

        await GenerateAsync(kit.SubjectId);
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[{kit.ViewName}] WHERE _RowKey = N'loc' AND _PermitId IS NULL"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[{kit.ViewName}] WHERE _RowKey = N'utc' AND _PermitId = {kit.PermitA}"));
    }

    /// <summary>
    /// F248: both views open the values of a row as JSON, and a text that is none would stop them for every row. The sync writes that text only with
    /// <c>CalcSubjectValues.ToJson</c>, so whatever the source sends (broken characters, brackets, quotes, long texts) can be opened and keeps its number.
    /// </summary>
    /// <remarks>Mutation: join the text by hand in <c>CalcSubjectValues.ToJson</c> - error 13609 or a lost row.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F248")]
    public async Task No_text_of_a_source_stops_the_views_of_a_stream()
    {
        string[] texts = ["\ud83d", "a\udc00b", "\0\u0001\u001f", "\"\\/", "}{][,:", "\u2028\ufeff", "", new string('x', 9000) + "\""];
        var kit = await ArrangeAsync(withMethodology: true);
        await using (var db = Context())
        {
            for (var i = 0; i < texts.Length; i++)
            {
                var row = new CalcSubjectSourceRow(kit.SubjectId, $"odd{i}");
                var json = CalcSubjectValues.ToJson([new("EventId", $"odd{i}"), new("Loc", texts[i]), new("Vol", 100m + i), new("N" + texts[i][..Math.Min(5, texts[i].Length)], 1m)]);
                row.Set($"odd{i}", new DateTime(2026, 2, 11, 0, 0, 0, DateTimeKind.Utc), 202602, null, null, json, CalcSubjectValues.Hash(json), Now);
                db.CalcSubjectSourceRows.Add(row);
            }

            await db.SaveChangesAsync();
        }

        Assert.Equal(6 + texts.Length, (await RowsAsync(kit.SubjectId)).Count);

        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == kit.ViewName);
        var (_, data) = await ReadViewAsync(kit.ViewName);
        Assert.Equal(
            Enumerable.Range(0, texts.Length).Select(i => 100m + i),
            Enumerable.Range(0, texts.Length).Select(i => (decimal)data[$"odd{i}"]["Volume"]));
    }

    /// <summary>
    /// ✎ AC-L (міграція CalcSubjectReferenceStreams): довідковий потік без методології має рядки, дозвіл і вʼюху <c>rpt.cs_*</c>
    /// (вихідна колонка порожня — прогонів немає).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-L")]
    public async Task Довідковий_потік_без_методології_має_вʼюху_з_рядками_і_дозволом()
    {
        var kit = await ArrangeAsync(withMethodology: false);
        await using (var db = Context())
        {
            Assert.Null((await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == kit.SubjectId)).MethodologyId);
        }

        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == kit.ViewName);
        Assert.Equal(6, await CountAsync($"SELECT COUNT(*) FROM rpt.[{kit.ViewName}] WHERE Y_out IS NULL"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[{kit.ViewName}] WHERE _RowKey = N'r1' AND _PermitId = {kit.PermitA}"));
    }

    /// <summary>
    /// Контракт PR-2b ↔ PR-3 (#1113) на СПРАВЖНІЙ вʼюсі: набір звітності з джерелом «Зовнішній розрахунок» над згенерованою
    /// <c>rpt.cs_*</c> (імʼя — <c>rpt.fn_SafeViewName</c>) публікується й будує <c>rpt.ds_*</c>, що читає рядки потоку один в один:
    /// вхід, вихід поточного прогону, <c>_PeriodStatus</c> текстом → код стану, <c>_PeriodKey</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task Набір_звітності_над_справжньою_вʼюхою_потоку_читає_рядки_один_в_один()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created");
        string subjectCode;
        await using (var db = Context())
        {
            subjectCode = (await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == kit.SubjectId)).Code;
        }

        var code = "CSDS" + _tag;
        var source = new DatasetSourceSpec(
            "rows", string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.CalcSubject, null, null, null, null, [],
            new Dictionary<string, DatasetMapSpec>
            {
                ["Loc"] = new(ReportDatasetMapKind.Column, Column: "Location"),
                ["Vol"] = new(ReportDatasetMapKind.Column, Column: "Volume"),
                ["Y"] = new(ReportDatasetMapKind.Column, Column: "Y_out"),
                ["Period"] = new(ReportDatasetMapKind.Service, Service: "periodKey"),
            },
            [],
            subjectCode);
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, "SSRS",
            [new("Loc", ReportDatasetColumnKind.Text), new("Vol", ReportDatasetColumnKind.Number), new("Y", ReportDatasetColumnKind.Number),
             new("Period", ReportDatasetColumnKind.Number)],
            [source]);
        int id;
        await using (var db = Context())
        {
            var store = new ReportDatasetStore(db);
            id = (await store.CreateAsync(spec, Now, default))!.Value;
            var draft = await store.GetDraftAsync(id, default);
            Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
        }

        await using (var db = Context())
        {
            var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
            Assert.True(result.IsCurrent, $"{result.Action}: {result.Warning}");
            Assert.Contains($"FROM rpt.[{kit.ViewName}] AS s", (await db.Database
                .SqlQuery<string>($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'rpt.ds_' + {code}, N'V')) AS Value").ToListAsync()).Single(),
                StringComparison.Ordinal);
        }

        Assert.Equal(6, await CountAsync($"SELECT COUNT(*) FROM rpt.[ds_{code}] WHERE Vol = 12.5 AND _Status = 0"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[ds_{code}] WHERE Loc = N'A-17' AND Y = 4.5 AND _PeriodKey = 202602 AND Period = 202602"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[ds_{code}] WHERE Loc = N'Z' AND Y IS NULL"));
    }

    /// <summary>
    /// ✎ sync-months-outside-project (AC-D): the generated view of a stream and a report dataset over it carry the reason why the numbers
    /// of a month are out of date, as the LAST column; the columns before it keep their places. A month without numbers has
    /// no reason. A dataset without a stream source does not get the column.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sync-months-outside-project")]
    public async Task Вʼюха_потоку_і_набір_над_нею_кажуть_що_числа_застаріли()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        string subjectCode;
        await using (var db = Context())
        {
            subjectCode = (await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == kit.SubjectId)).Code;
            var failed = CalculationRun.ForSubject(kit.SubjectId, 202602, null, Now);
            failed.Complete("Failed", Now, null, "failed");
            db.CalculationRuns.Add(failed);
            await db.SaveChangesAsync();
        }

        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created");
        var (columns, data) = await ReadViewAsync(kit.ViewName);
        Assert.Equal("_OutdatedReason", columns[^1]);
        Assert.Equal((4.5m, "LastRunFailed"), ((decimal)data["r1"]["Y_out"], (string)data["r1"]["_OutdatedReason"]));
        Assert.Equal(DBNull.Value, data["r3"]["_OutdatedReason"]);

        var code = "CSOD" + _tag;
        var source = new DatasetSourceSpec(
            "rows", string.Empty, string.Empty, string.Empty, ReportDatasetSourceShape.CalcSubject, null, null, null, null, [],
            new Dictionary<string, DatasetMapSpec> { ["Y"] = new(ReportDatasetMapKind.Column, Column: "Y_out") }, [], subjectCode);
        var spec = new ReportDatasetSpec(
            ReportDatasetSpec.CurrentSchema, code, new Dictionary<string, string> { ["en"] = code }, null, "SSRS",
            [new("Y", ReportDatasetColumnKind.Number)], [source]);
        await using (var db = Context())
        {
            var store = new ReportDatasetStore(db);
            var id = (await store.CreateAsync(spec, Now, default))!.Value;
            var draft = await store.GetDraftAsync(id, default);
            Assert.NotNull(await store.PublishDraftAsync(id, draft!.RowVersion, 1, "test", Now, default));
            var result = Assert.Single(await new ReportDatasetViewGenerator(db).GenerateAsync(id, default));
            Assert.True(result.IsCurrent, $"{result.Action}: {result.Warning}");
        }

        Assert.Equal("_OutdatedReason", (await ReadDatasetColumnsAsync(code))[^1]);
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM rpt.[ds_{code}] WHERE _PeriodKey = 202602 AND Y = 4.5 AND _OutdatedReason = N'LastRunFailed'"));
        Assert.Equal(5, await CountAsync($"SELECT COUNT(*) FROM rpt.[ds_{code}] WHERE _PeriodKey <> 202602 AND _OutdatedReason IS NULL"));
    }

    private async Task<List<string>> ReadDatasetColumnsAsync(string code)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT TOP (0) * FROM rpt.[ds_{code}]";
        await using var reader = await command.ExecuteReaderAsync();
        return [.. Enumerable.Range(0, reader.FieldCount).Select(reader.GetName)];
    }

    /// <summary>
    /// ✎ PERF-6 (аудит calc-perf): PeriodKey у PARTITION BY і <c>cr.PeriodKey = r.PeriodKey</c> у виходах не змінюють жодного
    /// рядка: та сама вʼюха з колишнім текстом (без PeriodKey) дає рівно ті самі рядки (EXCEPT в обидва боки) — і для
    /// <c>rpt.cs_&lt;Code&gt;</c>, і для <c>rpt.v_CalcSubjectRow</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Період_у_розбитті_й_виходах_не_змінює_рядків_вʼюх()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == kit.ViewName);

        var oldCs = "perf6_cs_" + _tag;
        var oldRow = "perf6_row_" + _tag;
        try
        {
            var cs = await DefinitionAsync("rpt.[" + kit.ViewName.Replace("]", "]]", StringComparison.Ordinal) + "]");
            Assert.Contains("PARTITION BY b.PeriodKey, b.RowKey", cs, StringComparison.Ordinal);
            Assert.Contains("o.PeriodKey = r.PeriodKey AND ", cs, StringComparison.Ordinal);
            await ExecAsync(Before(cs, "rpt.[" + kit.ViewName.Replace("]", "]]", StringComparison.Ordinal) + "]", oldCs)
                .Replace("PARTITION BY b.PeriodKey, b.RowKey", "PARTITION BY b.RowKey", StringComparison.Ordinal)
                .Replace("o.PeriodKey = r.PeriodKey AND ", string.Empty, StringComparison.Ordinal));

            var row = await DefinitionAsync("rpt.v_CalcSubjectRow");
            Assert.Contains("PARTITION BY b.CalcSubjectId, b.PeriodKey, b.RowKey", row, StringComparison.Ordinal);
            await ExecAsync(Before(row, "rpt.v_CalcSubjectRow", oldRow)
                .Replace("PARTITION BY b.CalcSubjectId, b.PeriodKey, b.RowKey", "PARTITION BY b.CalcSubjectId, b.RowKey", StringComparison.Ordinal));

            var view = "rpt.[" + kit.ViewName.Replace("]", "]]", StringComparison.Ordinal) + "]";
            Assert.True(await CountAsync($"SELECT COUNT(*) FROM {view}") > 0);
            Assert.Equal(0, await CountAsync(
                $"SELECT COUNT(*) FROM ((SELECT * FROM {view} EXCEPT SELECT * FROM rpt.[{oldCs}]) UNION ALL (SELECT * FROM rpt.[{oldCs}] EXCEPT SELECT * FROM {view})) AS d"));
            Assert.Equal(0, await CountAsync(
                $"SELECT COUNT(*) FROM ((SELECT * FROM {view} WHERE _PeriodKey = 202602 EXCEPT SELECT * FROM rpt.[{oldCs}] WHERE _PeriodKey = 202602) UNION ALL (SELECT * FROM rpt.[{oldCs}] WHERE _PeriodKey = 202602 EXCEPT SELECT * FROM {view} WHERE _PeriodKey = 202602)) AS d"));
            var subject = $"CalcSubjectId = {kit.SubjectId}";
            Assert.True(await CountAsync($"SELECT COUNT(*) FROM rpt.v_CalcSubjectRow WHERE {subject}") > 0);
            Assert.Equal(0, await CountAsync(
                $"SELECT COUNT(*) FROM ((SELECT * FROM rpt.v_CalcSubjectRow WHERE {subject} EXCEPT SELECT * FROM rpt.[{oldRow}] WHERE {subject}) UNION ALL (SELECT * FROM rpt.[{oldRow}] WHERE {subject} EXCEPT SELECT * FROM rpt.v_CalcSubjectRow WHERE {subject})) AS d"));
        }
        finally
        {
            await ExecAsync($"DROP VIEW IF EXISTS rpt.[{oldCs}]; DROP VIEW IF EXISTS rpt.[{oldRow}];");
        }

        static string Before(string definition, string name, string replacement)
        {
            var at = definition.IndexOf(name, StringComparison.OrdinalIgnoreCase);
            Assert.True(at >= 0, name);
            return definition[..at] + "rpt.[" + replacement + "]" + definition[(at + name.Length)..];
        }
    }

    private async Task<string> DefinitionAsync(string view)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT OBJECT_DEFINITION(OBJECT_ID(@v))";
        command.Parameters.AddWithValue("@v", view);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    // ── помічники ───────────────────────────────────────────────────────────────────────────────────────────────

    private async Task ExecAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> CountAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private Task<bool> ViewExistsAsync(string view)
        => CountAsync($"SELECT COUNT(*) FROM sys.views WHERE schema_id = SCHEMA_ID(N'rpt') AND name = N'{view.Replace("'", "''", StringComparison.Ordinal)}'")
            .ContinueWith(t => t.Result == 1, TaskScheduler.Default);

    private sealed record Kit(int SubjectId, string ViewName, long PermitA);

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5; рішення 11-A, 23-A): під новими правилами потоків (<c>StreamEnforcement = 1</c>) звітні
    /// вʼюхи показують лише рядки місяців із проєктом-власником і заповнюють <c>ProjectId</c>/<c>ProjectCode</c> від власника;
    /// місяць без власника чи з власником-чернеткою у звіти й експорт не йде. Під старими правилами — усі рядки, проєкт NULL.
    /// Те саме правило в застосунку (<c>StreamOwner.WithoutProject</c> через сховище) — тотожне SQL-функції.
    /// </summary>
    /// <remarks>
    /// Мутації (докази): у <c>rpt.fn_CalcSubjectMonthScope</c> не зважати на <c>StreamEnforcement</c> власника — червоний крок
    /// «старі правила»; прибрати <c>sc.IsReported = 1</c> з будь-якої з трьох вʼюх — червоний крок «нові правила» цієї вʼюхи;
    /// не ховати чернетку — червоний крок «чернетка».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Рядки_без_проєкту_не_у_звітах_і_проєкт_від_власника_лише_під_новими_правилами()
    {
        var kit = await ArrangeAsync(withMethodology: true);
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == kit.ViewName);
        var (projectId, projectCode) = await LinkProjectAsync(kit.SubjectId);
        string[] in2026 = ["r1", "r2", "r3", "r5", "r6"];
        string[] all = ["r1", "r2", "r3", "r4", "r5", "r6"];
        int[] months = [202506, 202602, 202604, 202607, 202701];

        // Старі правила (як у день викочування): усі рядки, проєкт порожній — і з активним проєктом, і з чернеткою.
        foreach (var status in new[] { 1, 0 })
        {
            await ExecAsync($"UPDATE doc.Project SET StreamEnforcement = 0, [Status] = {status} WHERE Id = {projectId}");
            await AssertReportedAsync(kit, all, ["r1"], null, null, months, []);
        }

        // Нові правила, активний проєкт 2026: рядок 2025 року (r4) без проєкту — схований; решта — з проєктом-власником.
        await ExecAsync($"UPDATE doc.Project SET StreamEnforcement = 1, [Status] = 1 WHERE Id = {projectId}");
        await AssertReportedAsync(kit, in2026, ["r1"], projectId, projectCode, months, [202506, 202701]);

        // Нові правила, проєкт — чернетка (23-A): усі місяці «без проєкту», у звітах нічого.
        await ExecAsync($"UPDATE doc.Project SET [Status] = 0 WHERE Id = {projectId}");
        await AssertReportedAsync(kit, [], [], null, null, months, months);
    }

    /// <summary>
    /// ✎ project-window (етап 4d, рішення людини 13.12): ДОВІДКОВИЙ потік (без методології потоку й правил методології рядка)
    /// у звітах завжди й без коду проєкту — навіть коли під новими правилами його місяці «без проєкту».
    /// </summary>
    /// <remarks>Мутація: прибрати гілку <c>IsReference</c> у <c>rpt.fn_CalcSubjectMonthScope</c> — рядків 0, тест червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Довідковий_потік_у_звітах_завжди_і_без_коду_проєкту()
    {
        var kit = await ArrangeAsync(withMethodology: false);
        Assert.Contains(await GenerateAsync(kit.SubjectId), r => r.Action == "Created" && r.ViewName == kit.ViewName);
        var (projectId, _) = await LinkProjectAsync(kit.SubjectId);

        foreach (var status in new[] { 1, 0 })
        {
            await ExecAsync($"UPDATE doc.Project SET StreamEnforcement = 1, [Status] = {status} WHERE Id = {projectId}");

            Assert.Equal(6, await CountAsync($"SELECT COUNT(*) FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {kit.SubjectId} AND ProjectId IS NULL AND ProjectCode IS NULL"));
            Assert.Equal(6, await CountAsync($"SELECT COUNT(*) FROM rpt.[{kit.ViewName}] WHERE ProjectId IS NULL AND ProjectCode IS NULL"));
        }
    }

    /// <summary>
    /// Проєкт 2026 року (дати рівно рік), прив'язаний до потоку; свій на виклик. Проєкт БЕЗ документів: правило читає лише дати,
    /// статус і рівень правила проєкту. ⛔ Не <c>TestDocumentBuilder</c>: зайві документи в спільній тестовій базі зсувають
    /// статистику <c>doc.*</c>, а від неї залежать межі читань сусідніх класів (<c>ReportViewMonthOwnershipTests</c>: 9660 читань
    /// замість ≤ 9000 у наборі core-reporting) — тест не лишає того, що йому не потрібне.
    /// </summary>
    private async Task<(int Id, string Code)> LinkProjectAsync(int subjectId)
    {
        await using var db = Context();
        var code = $"CSP{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}_{_tag}";

        // Версія шаблону й політика періодів — будь-які наявні (FK); у порожній базі — один документ-фікстура.
        var templateVersionId = await db.TemplateVersions.AsNoTracking().OrderBy(v => v.Id).Select(v => v.Id).FirstOrDefaultAsync();
        if (templateVersionId == 0)
        {
            templateVersionId = (await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202610, columnCount: 1, rowCount: 1)).TemplateVersionId;
        }

        var policyId = await db.PeriodPolicies.AsNoTracking().OrderBy(x => x.Id).Select(x => x.Id).FirstAsync();
        var project = new Ecr.Domain.Entities.Documents.Project(
            EcrCode.Create(code), Name(code), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), templateVersionId,
            PeriodKind.Monthly, policyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        await ExecAsync($"""
            INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays) VALUES ({subjectId}, {project.Id}, 0, 0);
            """);
        return (project.Id, code);
    }

    /// <summary>
    /// Три звітні вʼюхи показують рівно <paramref name="rows"/> (результати — <paramref name="results"/>) з цим проєктом, а
    /// SQL-функція й застосунок однаково називають місяці «без проєкту».
    /// </summary>
    private async Task AssertReportedAsync(
        Kit kit, string[] rows, string[] results, int? projectId, string? projectCode, int[] months, int[] withoutProject)
    {
        var project = projectId is null ? "ProjectId IS NULL AND ProjectCode IS NULL" : $"ProjectId = {projectId} AND ProjectCode = N'{projectCode}'";
        Assert.Equal(rows, await KeysAsync($"SELECT RowKey FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {kit.SubjectId} AND {project}"));
        Assert.Equal(rows, await KeysAsync($"SELECT RowKey FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = {kit.SubjectId}"));
        Assert.Equal(rows, await KeysAsync($"SELECT [_RowKey] FROM rpt.[{kit.ViewName}] WHERE {project}"));
        Assert.Equal(rows, await KeysAsync($"SELECT [_RowKey] FROM rpt.[{kit.ViewName}]"));
        Assert.Equal(results, await KeysAsync($"SELECT SourceRowKey FROM rpt.v_FlaringResults WHERE CalcSubjectId = {kit.SubjectId} AND {project}"));
        Assert.Equal(results, await KeysAsync($"SELECT SourceRowKey FROM rpt.v_FlaringResults WHERE CalcSubjectId = {kit.SubjectId}"));

        var hidden = new List<int>();
        foreach (var month in months)
        {
            if (await CountAsync($"SELECT CAST(IsReported AS int) FROM rpt.fn_CalcSubjectMonthScope({kit.SubjectId}, {month})") == 0)
            {
                hidden.Add(month);
            }
        }

        Assert.Equal(withoutProject, hidden);
        await using var db = Context();
        var store = new Ecr.Infrastructure.Persistence.CalcSubjectStore(db, null!);
        Assert.Equal(withoutProject, (await store.PeriodsWithoutProjectAsync(kit.SubjectId, months, default)).Order());
    }

    private async Task<List<string>> KeysAsync(string query)
    {
        var keys = new List<string>();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query + " ORDER BY 1";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    private async Task<Kit> ArrangeAsync(bool withMethodology)
    {
        await using var db = Context();

        // Дозволи: тип із шапкою й двома довільними прапорцями.
        var header = new RegistryDef(EcrCode.Create($"PRM_CS{_tag}"), Name("Header"), isTemporal: true);
        db.RegistryDefs.Add(header);
        await db.SaveChangesAsync();
        var fields = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordinal = 0;
        foreach (var (code, dataType) in new[]
                 {
                     ("Permit_Number", CellDataType.String), ("Issue_Date", CellDataType.Date), ("F_A", CellDataType.Bool),
                     ("F_B", CellDataType.Bool),
                 })
        {
            var field = new RegistryFieldDef(header.Id, EcrCode.Create(code), Name(code), dataType, ++ordinal);
            field.AssignSystemRole(code switch { "Permit_Number" => "permit.number", "Issue_Date" => "permit.issueDate", _ => null });
            db.RegistryFieldDefs.Add(field);
            await db.SaveChangesAsync();
            fields[code] = field.Id;
        }

        var type = new PermitTypeDef(EcrCode.Create($"CS{_tag}"), Name("Rows"), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        type.Publish(1, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var pa = await PermitAsync(db, header.Id, fields, "PA", new(2026, 1, 1), new(2026, 3, 15), new(2025, 12, 1), "F_A");
        _ = await PermitAsync(db, header.Id, fields, "PB", new(2026, 3, 1), new(2026, 6, 1), new(2026, 2, 1), "F_B");

        // Потік: джерело, вʼюха, методологія (або без неї — довідковий).
        var source = new DataSource(EcrCode.Create("SRCV_" + _tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + _tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, "VIEW_" + _tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();

        int? methodologyId = null;   // ✎ міграція CalcSubjectReferenceStreams: потік без методології — довідковий
        var versionId = 0;
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        if (withMethodology)
        {
            var methodology = new Methodology(EcrCode.Create("CSV_" + _tag), Name("m"));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync();
            var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            db.MethodologyVersions.Add(version);
            await db.SaveChangesAsync();
            (methodologyId, versionId) = (methodology.Id, version.Id);
        }

        var subjectCode = "CSV_" + _tag;
        var subject = new CalcSubject(
            subjectCode, "Rows " + _tag, source.Id, string.Empty, "EventId", "Start", methodologyId, CalcSubjectGrain.Event, null,
            new CalcSubjectStreamSettings(entity.Id, "EventId", null, null, null, "Loc", type.Code, CalcSubjectUnpackKind.None, null, null, false, null));
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();

        db.CalcSubjectPermitRules.Add(new CalcSubjectPermitRule(subject.Id, 1, CalcSubjectRuleOp.StartsWith, "a", "F_A"));
        db.CalcSubjectPermitRules.Add(new CalcSubjectPermitRule(subject.Id, 2, CalcSubjectRuleOp.Contains, "-1", "F_B"));
        short n = 0;
        foreach (var (kind, src, name, typeName, visible) in new[]
                 {
                     (CalcSubjectViewColumnKind.Input, "LOC", "Location", "Text", true),   // ключ без регістру
                     (CalcSubjectViewColumnKind.Input, "Vol", "Volume", "Number", true),
                     (CalcSubjectViewColumnKind.Input, "Start", "StartAt", "Date", true),
                     (CalcSubjectViewColumnKind.Output, "Y", "Y_out", "Number", true),
                     (CalcSubjectViewColumnKind.Permit, "PermitNumber", "Permit", "Text", true),
                     (CalcSubjectViewColumnKind.Service, "RowDate", "RowDateCol", "Date", true),
                     (CalcSubjectViewColumnKind.Permit, "Bogus", "BadColumn", "Text", true),
                     (CalcSubjectViewColumnKind.Input, "Vol", "Hidden", "Number", false),
                 })
        {
            db.CalcSubjectViewColumns.Add(new CalcSubjectViewColumn(subject.Id, ++n, kind, src, name, typeName, visible));
        }

        foreach (var (key, loc, date) in new[]
                 {
                     ("r1", "A-17", new DateTime(2026, 2, 10, 6, 30, 0)), ("r2", " d-1 ", new DateTime(2026, 4, 5)),
                     ("r3", "Z", new DateTime(2026, 4, 6)), ("r4", "A-1", new DateTime(2025, 6, 1)),
                     ("r5", "d-1", new DateTime(2026, 7, 1)), ("r6", "A-1", new DateTime(2026, 4, 10)),
                 })
        {
            var row = new CalcSubjectSourceRow(subject.Id, key);
            var json = CalcSubjectValues.ToJson(
                [new("EventId", key), new("Loc", loc), new("Vol", 12.5m), new("Start", date)]);
            row.Set(key, DateTime.SpecifyKind(date, DateTimeKind.Utc), date.Year * 100 + date.Month, date, null, json,
                CalcSubjectValues.Hash(json), Now);
            db.CalcSubjectSourceRows.Add(row);
        }

        await db.SaveChangesAsync();

        if (withMethodology)
        {
            // Поточний прогін лютого (Y = 4.5) і замінений (Y = 99): у вʼюсі — лише поточний.
            var old = CalculationRun.ForSubject(subject.Id, 202602, null, Now);
            var current = CalculationRun.ForSubject(subject.Id, 202602, null, Now);
            db.CalculationRuns.AddRange(old, current);
            await db.SaveChangesAsync();
            old.Complete("Succeeded", Now, null, null);
            old.Supersede();
            current.Complete("Succeeded", Now, null, null);
            current.MakeCurrent();
            db.CalculationResults.Add(await WithIdAsync(db, CalculationResult.ForSubject(old.Id, subject.Id, versionId, 202602, "r1", "Y", 99m, unitId)));
            db.CalculationResults.Add(await WithIdAsync(db, CalculationResult.ForSubject(current.Id, subject.Id, versionId, 202602, "r1", "Y", 4.5m, unitId)));
            await db.SaveChangesAsync();
        }

        return new Kit(subject.Id, "cs_" + subjectCode, pa);
    }

    private async Task<long> PermitAsync(
        EcrDbContext db, int headerDef, Dictionary<string, int> fields, string code, DateOnly from, DateOnly to, DateOnly issue, string flag)
    {
        var entry = new RegistryEntry(headerDef, EcrCode.Create($"{code}_{_tag}"), Name(code), 1, DateTime.UtcNow);
        entry.SetValidity(from, to);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        Set(db, entry, fields["Permit_Number"], CellDataType.String, $"{code} {_tag}");
        Set(db, entry, fields["Issue_Date"], CellDataType.Date, issue);
        Set(db, entry, fields["F_A"], CellDataType.Bool, flag == "F_A");
        Set(db, entry, fields["F_B"], CellDataType.Bool, flag == "F_B");
        await db.SaveChangesAsync();
        return entry.Id;
    }

    /// <summary>Id результату — з послідовності, як у записувача прогону (властивість Id не генерується EF).</summary>
    private static async Task<CalculationResult> WithIdAsync(EcrDbContext db, CalculationResult result)
    {
        var id = (await db.Database.SqlQuery<long>($"SELECT NEXT VALUE FOR calc.CalculationResultSeq AS Value").ToListAsync()).Single();
        typeof(CalculationResult).GetProperty(nameof(CalculationResult.Id))!.SetValue(result, id);
        return result;
    }

    private static void Set(EcrDbContext db, RegistryEntry entry, int fieldId, CellDataType type, object? value)
    {
        var v = new RegistryValue(entry, fieldId);
        v.Set(type, value, null);
        db.RegistryValues.Add(v);
    }

    private async Task<Dictionary<string, (string Label, string? Flag, bool Unknown)>> RowsAsync(int subjectId)
    {
        var rows = new Dictionary<string, (string, string?, bool)>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT RowKey, PermitLabel, PermitFlagField, PermitUnknown, PermitId FROM rpt.v_CalcSubjectRow WHERE CalcSubjectId = @id";
        command.Parameters.AddWithValue("@id", subjectId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var unknown = reader.GetBoolean(3);
            Assert.Equal(unknown, reader.IsDBNull(4));
            rows[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), unknown);
        }

        return rows;
    }

    private async Task<IReadOnlyList<Application.Ports.CalcSubjectViewResult>> GenerateAsync(int? subjectId)
    {
        await using var db = Context();
        return await new CalcSubjectViewGenerator(db).GenerateAsync(subjectId, default);
    }

    private async Task<(List<string> Columns, Dictionary<string, Dictionary<string, object>> Data)> ReadViewAsync(string view)
    {
        var columns = new List<string>();
        var data = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM rpt.[{view}]";
        await using var reader = await command.ExecuteReaderAsync();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.GetValue(i);
            }

            data[reader.GetString(0)] = row;
        }

        return (columns, data);
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
