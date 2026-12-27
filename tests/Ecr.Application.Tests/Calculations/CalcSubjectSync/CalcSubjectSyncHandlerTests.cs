using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3): синк потоку — діапазон із проєктів, водяний знак лише разом із записом, прогін лише змінених
/// відкритих періодів.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    private const int SubjectId = 5;
    private const string IdText = "SELECT EventId FROM View_A";
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static readonly CalcSubjectInfo Subject = new(
        SubjectId, "STREAM_A", "Stream A", 2, "SRC", ExternalTransport.PiSqlClient, string.Empty, ["EventId"], null, 3, "M",
        CalcSubjectGrain.Event, null, true) { SourceEntityId = 9 };

    private static readonly CalcSubjectStreamSettings Stream = new(
        9, "EventId", "Modified", null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null);

    private static readonly CalcSubjectProjectLink Project2026 = new(
        1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);

    /// <summary>
    /// Збій читання — водяний знак не рухається, стан <c>Failed</c>. ✎ SRC-3 (аудит calc-perf): сирий текст драйвера (тут — з
    /// іменем сервера) у стан синку, який читає екран потоку, не йде: лише безпечний текст з кодом і кореляцією. До правки
    /// в стан писався <c>ex.Message</c> як є — тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Збій_читання_не_рухає_водяний_знак_і_пише_Failed()
    {
        var (handler, store, source, jobs) = Create();
        source.Failure = new InvalidOperationException("RTQP timeout on pi-host-01.internal");
        string? recorded = null;
        await store.RecordSyncFailureAsync(SubjectId, Arg.Do<string>(m => recorded = m), Now, Arg.Any<CancellationToken>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.SyncAsync(SubjectId, null, default));

        await store.DidNotReceiveWithAnyArgs().CommitSyncAsync(default!, default);
        Assert.NotNull(recorded);
        Assert.DoesNotContain("pi-host-01", recorded, StringComparison.Ordinal);
        Assert.Contains("correlation", recorded, StringComparison.Ordinal);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default);
    }

    /// <summary>✎ SRC-3: власний виняток продукту (стеля дельти, немає колонки) — його текст пишеться в стан як є.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Збій_власним_винятком_пише_його_текст()
    {
        var (handler, store, source, _) = Create();
        source.Failure = new Ecr.Application.Errors.BusinessRuleException(Ecr.Domain.Errors.ErrorCodes.MethodologyInvalid, "Потік STREAM_A: немає колонки.");

        await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => handler.SyncAsync(SubjectId, null, default));

        await store.Received(1).RecordSyncFailureAsync(SubjectId, "Потік STREAM_A: немає колонки.", Now, Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Записує_дельту_з_новим_водяним_знаком_і_ставить_лише_відкриті_змінені_періоди()
    {
        var (handler, store, source, jobs) = Create();
        store.ApprovedPeriodsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 202602 });
        source.Rows =
        [
            ["E1", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 6, 0, 0, 0, DateTimeKind.Utc), 1m],
            ["E2", new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Utc), 2m],
            ["E3", new DateTime(2026, 4, 5, 0, 0, 0, DateTimeKind.Utc), null, 3m],
        ];
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, 7, default);

        var written = writes[^1];
        Assert.Equal(["E1", "E3"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey)); // E2 — погоджений лютий: лише проблема
        Assert.Equal("E2", Assert.Single(writes.SelectMany(w => w.Conflicts)).RowKey);
        Assert.Equal(new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Utc), written.Watermark);
        Assert.Equal(Sig([Project2026]), written.RangeSignature);
        Assert.Equal([202603, 202604], result.EnqueuedPeriods);
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202603), Arg.Any<CalcSubjectRunRequest>(), Arg.Any<CancellationToken>(), 7);
        await jobs.DidNotReceive().EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202602), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        // ✎ integ-pi-sync-live-load: без водяного знаку — одне читання повних рядків на місяць до «зараз + доба» (ID звірки — з
        // нього ж; окремого читання ID немає).
        Assert.Empty(source.IdCalls);
        Assert.Equal(12, source.RowCalls.Count);
        Assert.Equal(new SyncInterval(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Now + SyncChunks.FutureMargin), source.RowInterval(^1));
        Assert.All(source.Calls, c => Assert.Equal(CalcSubjectSyncHandler.NoWatermark, c.Parameters["Modified"]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Водяний_знак_діє_лише_доки_діапазон_той_самий()
    {
        var (handler, store, source, _) = Create();
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var signature = Sig([Project2026]);
        source.Rows =
        [
            ["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1m],
            ["E2", new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc), 2m],
        ];
        // Обидва рядки вже є (інакше новий рядок іде в дельту завжди — огляд #1139 HIGH).
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E2", "E2", new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
        ]);
        var writes = Capture(store);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(["E2"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey)); // E1 змінено до знаку — поза дельтою

        writes.Clear();
        source.Calls.Clear();
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo("other-range", mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(["E1", "E2"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.All(source.Calls, c => Assert.Equal(CalcSubjectSyncHandler.NoWatermark, c.Parameters["Modified"]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Зникла_подія_видаляється_а_її_відкритий_період_перераховується()
    {
        var (handler, store, source, jobs) = Create();
        source.Rows =
        [
            ["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), null, 1m],
            ["E2", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), null, 2m],
        ];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E2", "E2", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
            new CalcSubjectRowHead("OLD", "E0", new DateTime(2020, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202005, "x"), // поза діапазоном
        ]);
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        var written = writes[^1];
        Assert.Equal(["E9"], writes.SelectMany(w => w.DeleteKeys));
        Assert.True(written.Reconciled);
        Assert.Equal(2, written.SourceRows);
        Assert.Equal([202603, 202605], result.EnqueuedPeriods); // березень — змінений хеш E1/E2, травень — видалений E9
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202605), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_проєктів_нічого_не_читає_і_не_видаляє()
    {
        var (handler, store, source, _) = Create(links: []);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Null(source.LastParameters);
        Assert.Empty(written!.DeleteKeys);
        Assert.Equal(Sig([]), written.RangeSignature); // ✎ integ-pi-sync-own-query: діапазону немає — лише відбиток конфігурації
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Запобіжник_звірки_діє_на_період_кожного_проєкту_а_не_на_обʼєднання()
    {
        // review HIGH-1: 2025 — 900 наших подій, джерело за 2025 порожнє; 2026 — 1000 і всі є. Обʼєднаний діапазон бачив
        // 1000 × 2 ≥ 1900 і видаляв 900 рядків 2025-го; за проєктом 2025 джерело порожнє — видалення пропускаються.
        var p2025 = new CalcSubjectProjectLink(2, "P25", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [p2025, Project2026]);
        var y2025 = Enumerable.Range(0, 900).Select(i => $"A{i}").ToList();
        var y2026 = Enumerable.Range(0, 1000).Select(i => $"B{i}").ToList();
        source.Rows = [.. y2026.Select(id => new object?[] { id, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), null, 1m })];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
            [.. y2025.Select(id => new CalcSubjectRowHead(id, id, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), 202506, "x")),
             .. y2026.Select(id => new CalcSubjectRowHead(id, id, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), 202606, "x"))]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Equal(900, writes.Sum(w => w.SkippedDeletes));
        Assert.False(writes[^1].Reconciled);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Період_рядка_без_колонки_дати_за_поясом_проєкту_що_його_бачить()
    {
        // review MED-2: 31.01 21:00Z — у UTC+5 це вже лютий, в UTC — січень. Рядок бачить лише проєкт UTC (фільтр UTC+5 його
        // відкидає) — період січень, а не пояс проєкту з меншим Id.
        var east = new CalcSubjectProjectLink(
            1, "EAST", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0,
            [new CalcSubjectRuleInfo(0, "Value", CalcSubjectRuleOp.Equals, "99")]);
        var utc = new CalcSubjectProjectLink(2, "UTC", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [east, utc]);
        source.Rows =
        [
            ["E1", new DateTime(2026, 1, 31, 21, 0, 0, DateTimeKind.Utc), null, 1m],
            ["E2", new DateTime(2026, 1, 31, 21, 0, 0, DateTimeKind.Utc), null, 99m],
        ];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var upserts = writes.SelectMany(w => w.Upserts).ToList();
        Assert.Equal(202601, upserts.Single(u => u.RowKey == "E1").PeriodKey);
        Assert.Equal(202602, upserts.Single(u => u.RowKey == "E2").PeriodKey); // бачать обидва — пояс меншого Id

        // ✎ огляд #1112 №4: місцевий день рядка (за ним — вікно дозволу) — той самий пояс, що й період.
        Assert.Equal(new DateTime(2026, 1, 31), upserts.Single(u => u.RowKey == "E1").LocalDate);
        Assert.Equal(new DateTime(2026, 2, 1), upserts.Single(u => u.RowKey == "E2").LocalDate);
    }

    /// <summary>
    /// ✎ fx-shadow-stream-binding (AC-0, live b64 FLERT_INT_SG_PI 202512): PI віддає час у UTC; подія 01.01 02:00 Атирау
    /// (31.12 21:00Z) з колонкою дати StartTime лягала в грудень з датою реєстру 01.01 → «registry date outside the document
    /// period». Рядок зберігається в місцевому часі проєкту: період і дата — січень, StartTime/EndTime у значеннях — місцеві
    /// (їх читає методологія), чиста дата (00:00:00) — без зсуву.
    /// </summary>
    /// <remarks>Мутація: значення без переведення в місцевий час — червоніють період, дата рядка й значення.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Час_джерела_UTC_зберігається_місцевим_і_колонка_дати_дає_місцевий_місяць()
    {
        var atyrau = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [atyrau], subject: Subject with { DateColumn = "StartTime" });
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "EndTime", "Midnight"];
        source.Rows =
        [
            ["E1", new DateTime(2025, 12, 31, 21, 0, 0), null, 1m, new DateTime(2026, 1, 1, 21, 0, 0), new DateTime(2026, 3, 5)],
        ];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var row = writes.SelectMany(w => w.Upserts).Single(u => u.RowKey == "E1");
        Assert.Equal((202601, (DateTime?)new DateTime(2026, 1, 1), new DateTime(2026, 1, 1)), (row.PeriodKey, row.RowDate, row.LocalDate));
        Assert.Equal(new DateTime(2025, 12, 31, 21, 0, 0), row.SourceTime);   // час події для діапазонів — UTC, як був
        var values = CalcSubjectValues.FromJson(row.ValuesJson).ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(new DateTime(2026, 1, 1, 2, 0, 0), values["StartTime"]);
        Assert.Equal(new DateTime(2026, 1, 2, 2, 0, 0), values["EndTime"]);
        // Огляд #1123 MED1: 00:00Z у PI — мітка часу, не «чиста дата»: зсувається так само, як StartTime/EndTime.
        Assert.Equal(new DateTime(2026, 3, 5, 5, 0, 0), values["Midnight"]);
        Assert.Equal(CalcSubjectValues.Hash(CalcSubjectValues.ToJson(
            [new("EventId", "E1"), new("StartTime", new DateTime(2025, 12, 31, 21, 0, 0)), new("Modified", null), new("Value", 1m),
             new("EndTime", new DateTime(2026, 1, 1, 21, 0, 0)), new("Midnight", new DateTime(2026, 3, 5))])), row.PreviousFormHash);
    }

    /// <summary>F248: what the sync hands over to be stored can be read back, whatever text the source sends: the views and the calculation open it.</summary>
    /// <remarks>Mutation: cut the text of the values in <c>CalcSubjectSyncHandler.Unpack</c> as the row key is cut - red.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "F248")]
    public async Task The_values_handed_over_to_be_stored_are_always_json()
    {
        string[] texts = ["plain", "a\udc00b", "\0\u001f", "\"\\", "}{][", new string('x', 9000) + "\""];
        var (handler, store, source, _) = Create(links: [Project2026]);
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "Note"];
        source.Rows = [.. texts.Select((t, i) => new object?[] { $"E{i}", new DateTime(2026, 1, 5), null, 7m, t })];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var upserts = writes.SelectMany(w => w.Upserts).ToList();
        Assert.Equal(texts.Length, upserts.Count);
        Assert.All(upserts, u => Assert.Equal(7m, CalcSubjectValues.FromJson(u.ValuesJson).Single(v => v.Key == "Value").Value));
    }

    /// <summary>Пояс клієнта драйвера: +2 (листопад на клієнті FLE).</summary>
    private static readonly TimeZoneInfo Client = TimeZoneInfo.CreateCustomTimeZone("Test +2", TimeSpan.FromHours(2), "Test +2", "Test +2");

    /// <summary>
    /// ✎ pi-sql-local-time (огляд #1126 HIGH): рядки погодженого періоду, записані до переведення часу драйвера, мають хеш сирого
    /// часу клієнта з позначкою UTC (до #1123) або його «місцевої» форми (#1123). Те саме джерело після переведення — без змін,
    /// а не «змінено після погодження» на кожному рядку.
    /// </summary>
    /// <remarks>
    /// Мутація: SyncPlan без колишніх форм — два конфлікти. ✎ fx-pisql-timezone-utc: <paramref name="utcSession"/> — сесія драйвера
    /// вже в UTC (<c>DriverZone</c> = UTC), а старі форми — у поясі клієнта (<c>LegacyDriverZone</c>); мутація «LegacyHashes з
    /// DriverZone» — два конфлікти у випадку true.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Рядки_погодженого_періоду_в_старих_формах_часу_не_є_змінами(bool utcSession)
    {
        var site = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [site]);
        source.DriverZone = utcSession ? TimeZoneInfo.Utc : Client;
        source.LegacyDriverZone = utcSession ? Client : null;
        source.Rows =
        [
            ["E1", new DateTime(2026, 11, 9, 19, 0, 0, DateTimeKind.Utc), null, 1m],
            ["E2", new DateTime(2026, 11, 9, 19, 0, 0, DateTimeKind.Utc), null, 2m],
            ["E3", new DateTime(2026, 11, 9, 19, 0, 0, DateTimeKind.Utc), null, 3m],
        ];
        static string Hash(string id, DateTime start, decimal value) => CalcSubjectValues.Hash(CalcSubjectValues.ToJson(
            [new("EventId", id), new("StartTime", start), new("Modified", null), new("Value", value)]));
        var sourceTime = new DateTime(2026, 11, 9, 21, 0, 0, DateTimeKind.Utc);
        store.ApprovedPeriodsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 202611 });
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", sourceTime, 202611, Hash("E1", new DateTime(2026, 11, 9, 21, 0, 0), 1m)), // до #1123
            new CalcSubjectRowHead("E2", "E2", sourceTime, 202611, Hash("E2", new DateTime(2026, 11, 10, 2, 0, 0), 2m)),  // #1123
            new CalcSubjectRowHead("E3", "E3", sourceTime, 202611, Hash("E3", new DateTime(2026, 11, 10, 2, 0, 0), 9m)),  // справжня зміна
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        // fx-pisql-timezone-utc: pre-12.12 forms (E1 raw client time, E2 its local form) are recognised through the client
        // zone even when the driver session is UTC — neither is reported as changed after approval.
        Assert.DoesNotContain(writes.SelectMany(w => w.Conflicts), c => c.RowKey is "E1" or "E2");
        Assert.Equal("E3", Assert.Single(writes.SelectMany(w => w.Conflicts)).RowKey);
        Assert.Empty(writes.SelectMany(w => w.Upserts));
    }

    /// <summary>
    /// ✎ pi-sql-local-time (огляд #1126 MED): водяний знак із підписом без мітки UTC записано до переведення (місцевий час клієнта
    /// з позначкою UTC) — перший синк читає повністю; новий підпис має мітку, і далі знак діє.
    /// </summary>
    /// <remarks>Мутація: підпис без мітки — старий знак іде в запит.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Водяний_знак_до_переведення_часу_драйвера_скидається_один_раз()
    {
        var (handler, store, source, _) = Create();
        source.DriverZone = Client;
        source.Rows = [["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 1m]];
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var old = SyncRange.Signature(SyncRange.Union([Project2026])); // підпис старого формату: без мітки UTC і без відбитка конфігурації
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(old, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey)); // старий знак не діє: повне читання
        var signature = writes[^1].RangeSignature;
        Assert.Equal(Sig([Project2026], utc: true), signature);
        Assert.StartsWith(old + CalcSubjectSyncHandler.UtcWatermarkMark + SyncSignature.ConfigMark, signature, StringComparison.Ordinal);

        writes.Clear();
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x")]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        await handler.SyncAsync(SubjectId, null, default);
        Assert.Empty(writes.SelectMany(w => w.Upserts)); // новий підпис — знак діє: наявний E1 змінено до нього
    }

    /// <summary>✎ pi-sql-local-time (огляд #1126 LOW): час ТЕКСТОМ без поясу з драйвера — місцевий час клієнта; з поясом — як є.</summary>
    /// <remarks>Мутація: текст без поясу як UTC — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Час_текстом_з_драйвера_переводиться_з_поясу_клієнта()
    {
        Assert.Equal(new DateTime(2026, 11, 9, 19, 0, 0, DateTimeKind.Utc), CalcSubjectSyncHandler.AsUtc("2026-11-09 21:00:00", Client));
        Assert.Equal(new DateTime(2026, 11, 9, 21, 0, 0, DateTimeKind.Utc), CalcSubjectSyncHandler.AsUtc("2026-11-09T21:00:00Z", Client));
        Assert.Equal(new DateTime(2026, 11, 9, 21, 0, 0, DateTimeKind.Utc), CalcSubjectSyncHandler.AsUtc("2026-11-09 21:00:00"));
        Assert.Equal(DateTimeKind.Utc, CalcSubjectSyncHandler.AsUtc("2026-11-09 21:00:00", Client)!.Value.Kind);
    }

    /// <summary>
    /// ✎ pi-sql-local-time: адаптер PI SQL віддає час уже в UTC з Kind=Utc (драйвер — 21:00 листопада на клієнті FLE, межа
    /// ODBC — 19:00Z). Рядок лягає в північ наступного дня об'єкта рівно одним переведенням, а колишня форма — UTC.
    /// </summary>
    /// <remarks>
    /// Фіксує поведінку (обробник уже переводив UTC → пояс проєкту один раз): падає, якщо Kind=Utc почне зсуватись удруге або
    /// не зсуватись; виправлення адаптера він не доводить — це роблять PiSqlClientClockTests.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Час_адаптера_з_Kind_Utc_переводиться_в_пояс_проєкту_один_раз()
    {
        var site = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [site], subject: Subject with { DateColumn = "StartTime" });
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "EndTime"];
        var start = new DateTime(2026, 11, 30, 19, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2026, 12, 1, 19, 0, 0, DateTimeKind.Utc);
        source.Rows = [["E1", start, null, 1m, end]];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var row = writes.SelectMany(w => w.Upserts).Single(u => u.RowKey == "E1");
        Assert.Equal((202612, (DateTime?)new DateTime(2026, 12, 1), new DateTime(2026, 12, 1)), (row.PeriodKey, row.RowDate, row.LocalDate));
        Assert.Equal(start, row.SourceTime);
        var values = CalcSubjectValues.FromJson(row.ValuesJson).ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0), values["StartTime"]);
        Assert.Equal(new DateTime(2026, 12, 2, 0, 0, 0), values["EndTime"]);
        Assert.Equal(CalcSubjectValues.Hash(CalcSubjectValues.ToJson(
            [new("EventId", "E1"), new("StartTime", start), new("Modified", null), new("Value", 1m), new("EndTime", end)])), row.PreviousFormHash);
    }

    /// <summary>
    /// ✎ fx-shadow-stream-binding (огляд #1123 HIGH): SQL-джерело (FLERT старих суб'єктів 11–15) уже віддає місцевий час — значення,
    /// дата й період без зсуву, колишньої форми немає.
    /// </summary>
    /// <remarks>Мутація: переведення для будь-якого транспорту — червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task SQL_джерело_місцевого_часу_зберігається_без_зсуву()
    {
        var atyrau = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var (handler, store, source, _) = Create(
            links: [atyrau], subject: Subject with { DateColumn = "StartTime", Transport = ExternalTransport.Sql });
        source.Transport = ExternalTransport.Sql;
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "EndTime"];
        source.Rows = [["E1", new DateTime(2026, 1, 31, 22, 0, 0), null, 1m, new DateTime(2026, 2, 1, 1, 0, 0)]];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var row = writes.SelectMany(w => w.Upserts).Single(u => u.RowKey == "E1");
        Assert.Equal((202601, (DateTime?)new DateTime(2026, 1, 31)), (row.PeriodKey, row.RowDate));
        var values = CalcSubjectValues.FromJson(row.ValuesJson).ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(new DateTime(2026, 1, 31, 22, 0, 0), values["StartTime"]);
        Assert.Equal(new DateTime(2026, 2, 1, 1, 0, 0), values["EndTime"]);
        Assert.Null(row.PreviousFormHash);
    }

    /// <summary>
    /// ✎ calc-pi-2b (AC-L): довідковий потік (без методології й правил рядка) не рахується — синк пише рядки, а брудні періоди
    /// лише знімає, без постановки прогону (прогін однаково відмовив би 0409).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Довідковий_потік_пише_рядки_і_знімає_брудні_періоди_без_постановки_прогону()
    {
        var (handler, store, source, jobs) = Create(subject: Subject with { MethodologyId = null });
        source.Rows = [["E1", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), null, 1m]];

        var result = await handler.SyncAsync(SubjectId, 7, default);

        Assert.Empty(result.EnqueuedPeriods);
        await store.Received(1).CommitSyncAsync(Arg.Is<CalcSubjectSyncWrite>(w => w.Upserts.Count == 1), Arg.Any<CancellationToken>());
        await store.Received(1).ClearDirtyPeriodsAsync(SubjectId, Arg.Is<IReadOnlyList<int>>(p => p.Count == 1 && p[0] == 202603), Arg.Any<CancellationToken>());
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default);
    }

    /// <summary>
    /// ✎ debts-1216 (огляд #1284 MED): потік без своєї методології, чиї правила (лише фільтри) теж без методології, — довідковий
    /// за тим самим предикатом, що й прогін (<c>RuleMatcher.IsReference</c>): синк знімає брудні періоди й НЕ ставить прогонів,
    /// які всі впали б 0409. До виправлення синк дивився лише на «правил немає» і ставив прогін.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Потік_з_правилами_без_методології_довідковий_і_синк_не_ставить_прогонів_що_впадуть()
    {
        var (handler, store, source, jobs) = Create(
            subject: Subject with { MethodologyId = null },
            rules: [new CalcSubjectRuleInfo(0, "Value", CalcSubjectRuleOp.Equals, "1")]);
        source.Rows = [["E1", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), null, 1m]];

        var result = await handler.SyncAsync(SubjectId, 7, default);

        Assert.Empty(result.EnqueuedPeriods);
        await store.Received(1).ClearDirtyPeriodsAsync(SubjectId, Arg.Is<IReadOnlyList<int>>(p => p.Count == 1 && p[0] == 202603), Arg.Any<CancellationToken>());
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default);
    }

    private static ICalcSubjectRowSource? RulesOf(IReadOnlyList<CalcSubjectRuleInfo>? rules)
    {
        if (rules is null)
        {
            return null;
        }

        var source = Substitute.For<ICalcSubjectRowSource>();
        source.ReadMethodologyRulesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(rules);
        return source;
    }

    /// <summary>
    /// ✎ fx-calc-streams-live-ready (AC-1, AC-2): запит потоку — з його визначення (SourceQuery); і ID-звірка, і дельта йдуть
    /// ним (той самий ключ перевизначення), ID — з колонки ID потоку результату. Подія з іншої вʼюхи запиту (ручна) не
    /// вважається зниклою; зникла — видаляється.
    /// </summary>
    /// <remarks>
    /// Мутації (докази): звірка за <c>ViewQuery</c> сирої вʼюхи замість власного запиту — червоніє перевірка тексту запиту;
    /// ID з першої колонки замість колонки ID потоку — червоніє видалення (E5 вважається зниклою).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-2")]
    public async Task Звірка_і_дельта_йдуть_власним_запитом_потоку_і_не_видаляють_подій_інших_вʼюх_запиту()
    {
        const string query = "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Auto_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified"
                             + " UNION ALL SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Manual_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd AND Modified >= @Modified";
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = query });
        source.Columns = ["Value", "StartTime", "Modified", "EventId"]; // ID — не перша колонка
        source.RowsByQuery = q => q!.Contains("Manual_V", StringComparison.Ordinal)
            ? [[2m, new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), null, "E5"]] // з ручної вʼюхи
            : [[1m, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), null, "E1"]];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E5", "E5", new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
        ]);
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026], Subject with { SourceQuery = query }), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E9"], writes.SelectMany(w => w.DeleteKeys));   // E1/E5 не змінені після знаку (дельта порожня) — лишаються за звіркою ID
        Assert.Empty(writes.SelectMany(w => w.Upserts));
        // ✎ integ-pi-sync-live-load: гілки UNION ALL — по одній, кожен місяць до «зараз + доба» — один раз без знаку (звірка і
        // дельта з того самого читання, дельта — фільтром «нова подія або змінена не раніше знаку»).
        var branches = SyncQueryBounds.UnionAllBranches(query, "StartTime")!;
        Assert.Equal(2, branches.Count);
        Assert.Equal(24, source.Calls.Count);
        Assert.All(source.Calls.Select((c, i) => (c, i)), x => Assert.Equal(
            (RunCalcSubjectHandler.QueryKeyPrefix + "STREAM_A", branches[x.i % 2]), (x.c.QueryKey, x.c.Fallback)));
        Assert.Equal(new SyncInterval(Utc(2026, 1, 1, 0), Utc(2026, 2, 1, 0)), source.Interval(0));
        Assert.Equal(source.Interval(0), source.Interval(1));
        Assert.Equal(Now + SyncChunks.FutureMargin, source.Interval(23).ToUtc);
        Assert.All(source.Calls, c => Assert.Equal(CalcSubjectSyncHandler.NoWatermark, c.Parameters["Modified"]));
    }

    /// <summary>
    /// ✎ integ-pi-sync-own-query-months (live b66): власний запит безпечної форми (UNION, межі лише на StartTime) — перший синк
    /// читає помісячно, не одним запитом на весь діапазон; дельта бере місяць звірки, а не читає джерело вдруге (лише грудень,
    /// обрізаний до «зараз + доба», — окремо). Подія на межі місяців лягає рівно в один шматок і в один запис.
    /// </summary>
    /// <remarks>Мутація: <c>splittable = ownQuery is null &amp;&amp; …</c> (як до правки) — один виклик на весь рік, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Власний_запит_безпечної_форми_читається_помісячно()
    {
        const string query = "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Auto_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Manual_V WHERE EndTime IS NOT NULL AND StartTime >= @PeriodStart AND StartTime < @PeriodEnd";
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = query });
        source.RowsByQuery = q => q!.Contains("Auto_V", StringComparison.Ordinal)
            ? [["E1", Utc(2026, 2, 28, 23), null, 1m], ["E2", Utc(2026, 3, 1, 0), null, 2m]] // E2 рівно на межі — березень
            : [];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        // ✎ integ-pi-sync-live-load: 12 місяців до «зараз + доба» × 2 гілки UNION ALL — кожен місяць раз (звірка = дельта).
        Assert.Equal(24, source.Calls.Count);
        Assert.All(Enumerable.Range(0, 11), i => Assert.Equal(new SyncInterval(Utc(2026, i + 1, 1, 0), Utc(2026, i + 2, 1, 0)), source.Interval(2 * i)));
        Assert.Equal(new SyncInterval(Utc(2026, 12, 1, 0), Now + SyncChunks.FutureMargin), source.Interval(22));
        Assert.Equal([("E1", 202602), ("E2", 202603)], writes.SelectMany(w => w.Upserts).Select(u => (u.RowKey, u.PeriodKey)));
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// ✎ integ-pi-sync-own-query-months: власний запит з межею на іншій колонці часу (EndTime) помісячно не ділиться — подія,
    /// що почалась у березні й скінчилась у квітні, загубилась би на межі; такий потік читається цілим інтервалом, як раніше.
    /// </summary>
    /// <remarks>Мутація: ділити будь-який власний запит — 13 викликів замість одного, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Власний_запит_з_межею_на_іншій_колонці_читається_цілим_інтервалом()
    {
        const string query = "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Auto_V WHERE StartTime >= @PeriodStart AND EndTime < @PeriodEnd";
        var (handler, _, source, _) = Create(subject: Subject with { SourceQuery = query });

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(SyncRange.Of(Project2026), source.Interval(0));
        Assert.Single(source.Calls); // звірка без знаку — і дельта, тим самим прочитаним
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (AC-8; live b67: травень не вкладався в 300 с, повтор того самого місяця — теж): місяць, що не
    /// встиг, читається двома половинами, половина, що знову не встигла, — двома чвертями; ✎ integ-pi-sync-b71 (live b71: травень
    /// FLERT_INT_FG_PI не встиг і чвертю) — і далі навпіл до доби; шматок не довший за добу, що не встиг, — синк невдалий винятком,
    /// якого фонова задача не повторює, і з чесним текстом (лютий не записано, повтор — з лютого).
    /// </summary>
    /// <remarks>
    /// Мутації: повтор того самого місяця замість половин — межі спроб червоні; без межі тайм-аутів — 7 спроб.
    /// ✎ fx-pi-sync-heavy-month-flake: «не встиг» — тайм-аут команди адаптера (<see cref="HeavyTimeout"/>), а не годинник: зі
    /// справжнім тайм-аутом шматка звичайний місяць під навантаженням CI (Task.Run чекає потоку пулу) теж «не встигав».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Місяць_що_не_встиг_ділиться_на_половини_і_чверті_далі_невдача()
    {
        var (handler, store, source, _) = Create(); // тайм-аут шматка 30 с — у тесті не настає
        var attempts = new List<SyncInterval>();
        source.BeforeRead = (_, interval, _) =>
        {
            if (interval.FromUtc.Month == 2)
            {
                lock (attempts)
                {
                    attempts.Add(interval);
                }

                return HeavyTimeout(interval);
            }

            return Task.CompletedTask;
        };
        var writes = Capture(store);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal(
            [
                new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0)),
                new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 15, 0)),
                new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 8, 0)),
                new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 4, 12)),
                new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 2, 18)),
                new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 1, 21)),
            ],
            attempts);
        Assert.Single(writes); // січень записано, лютий — ні
        Assert.Contains("записане раніше лишається; повтор продовжить із 2026-02-01 00:00Z", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-2; live b71: «місяць … не прочитано за 300 с навіть частинами» українською в англійському UI): стан
    /// синку отримує не готовий текст, а конверт ключа каталогу з параметрами — текст мовою читача дає стан потоку.
    /// </summary>
    /// <remarks>Мутація: у стан — текст винятку (як до правки) — конверт не розбирається, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Тайм_аут_місяця_пише_в_стан_ключ_каталогу_а_не_текст()
    {
        var (handler, store, source, _) = Create();
        source.BeforeRead = (_, interval, _) => interval.FromUtc.Month == 2 ? HeavyTimeout(interval) : Task.CompletedTask;
        string? recorded = null;
        store.When(s => s.RecordSyncFailureAsync(SubjectId, Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()))
            .Do(ci => recorded = ci.ArgAt<string>(1));

        await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.True(JobProgressMessageCodec.TryDecode(recorded, out var envelope), recorded);
        Assert.Equal("extcalc.syncTimeout.resume", envelope.Key);
        Assert.Equal("2026-02-01 00:00", envelope.Params!["from"]);
        Assert.Equal("2026-03-01 00:00", envelope.Params["to"]);
        Assert.Equal("2026-02-01 00:00", envelope.Params["resume"]);
        Assert.False(string.IsNullOrEmpty(envelope.Params["code"]));
        Assert.False(string.IsNullOrEmpty(envelope.Params["seconds"]));
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (огляд L, MED): межа тайм-аутів — на гілку й місяць, тож без загальної межі синк міг читати годинами,
    /// тримаючи лок джерела. Загальна межа читання одного синку (<see cref="CalcSubjectSyncOptions.ReadBudget"/>) зупиняє синк із
    /// записаним, повтор продовжує з межі; у стані — ключ каталогу.
    /// </summary>
    /// <remarks>Мутація: без перевірки межі — синк дочитує всі місяці, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Загальна_межа_читання_зупиняє_синк_із_записаним()
    {
        var (handler, store, source, _) = Create(options: new CalcSubjectSyncOptions(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        {
            ReadBudget = TimeSpan.FromMilliseconds(1000),
        });
        // January is read at once, any later month takes longer than the whole budget: a busy machine changes neither.
        source.BeforeRead = (_, interval, ct) => interval.FromUtc.Month == 1 ? Task.CompletedTask : Task.Delay(1_100, ct);
        var writes = Capture(store);
        string? recorded = null;
        store.When(s => s.RecordSyncFailureAsync(SubjectId, Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()))
            .Do(ci => recorded = ci.ArgAt<string>(1));

        await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.True(JobProgressMessageCodec.TryDecode(recorded, out var envelope), recorded);
        Assert.Equal("extcalc.syncBudget.resume", envelope.Key);
        Assert.NotEmpty(writes);
        var progress = SyncProgress.Parse(writes[^1].RangeSignature, Sig([Project2026]));
        Assert.NotNull(progress);
        Assert.Equal(progress!.DoneUntilUtc.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), envelope.Params!["resume"]);
        Assert.True(progress.DoneUntilUtc < Utc(2026, 12, 1, 0), "синк мав зупинитися до кінця року");
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (AC-8): важкий місяць, який цілим не встиг, а половинами встигає, — синк успішний, рядки обох
    /// половин записано одним записом місяця, інші місяці — не діляться.
    /// </summary>
    /// <remarks>
    /// Мутація: без поділу (одразу невдача) — синк падає, лютого немає.
    /// ✎ fx-pi-sync-heavy-month-flake (CI: 15 читань замість 14 — звичайний місяць під навантаженням не вклався в справжню 1 с і
    /// теж поділився): «важкий» — лише цілий лютий, тайм-аутом команди адаптера (<see cref="HeavyTimeout"/>); тайм-аут шматка 30 с
    /// у тесті не настає, тож від годинника результат не залежить.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Важкий_місяць_читається_половинами_і_синк_успішний()
    {
        var (handler, store, source, _) = Create();
        source.Rows = [["E1", Utc(2026, 2, 3, 0), null, 1m], ["E2", Utc(2026, 2, 20, 0), null, 2m]];
        source.BeforeRead = (_, interval, _) => interval == new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0))
            ? HeavyTimeout(interval)
            : Task.CompletedTask;
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(23, source.Calls.Count); // 12 місяців + 2 половини лютого; ✎ integ-pi-sync-b71: березень–листопад (≥ 28 діб, як лютий, що не встиг) — одразу половинами; грудень обрізано до «зараз» — коротший, цілим
        Assert.Equal(["E1", "E2"], writes[1].Upserts.Select(u => u.RowKey).Order());
        Assert.Equal(12, writes.Count);
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-1; live b71, 14.12: FLERT_INT_FG_PI — травень не встиг ні цілим, ні половиною, ні чвертю, синк
    /// невдалий після 4 із 12 місяців; проба PI: вʼюха FlareEventFull_Auto_Day_V у травні ≈ 0,8–1,9 с на подію проти ≈ 0,26 с у
    /// січні, доба — 15–37 с): місяць, що читається лише шматками до двох діб, дочитується — синк успішний, рядки місяця записано.
    /// </summary>
    /// <remarks>Мутація: поділ лише до чвертей (глибина 2) — синк невдалий, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Важкий_місяць_дочитується_шматками_до_доби()
    {
        var (handler, store, source, _) = Create();
        source.Rows = [["E1", Utc(2026, 2, 3, 0), null, 1m], ["E2", Utc(2026, 2, 20, 0), null, 2m]];
        source.BeforeRead = (_, interval, _) => interval.FromUtc.Month == 2 && interval.ToUtc - interval.FromUtc > TimeSpan.FromDays(2)
            ? HeavyTimeout(interval)
            : Task.CompletedTask;
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(12, writes.Count);
        Assert.Equal(["E1", "E2"], writes[1].Upserts.Select(u => u.RowKey).Order());
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-1): межа тайм-аутів — на КОЖНУ гілку UNION ALL окремо. Live b71: власний запит FLERT_INT_FG_PI — чотири
    /// вʼюхи; спільна на місяць межа (3) вичерпувалась, навіть коли кожна гілка окремо дочитувалась половинами.
    /// </summary>
    /// <remarks>Мутація: одна межа на місяць для всіх гілок — третя гілка вичерпує її, синк невдалий.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Межа_тайм_аутів_діє_на_кожну_гілку_окремо()
    {
        const string query = "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM A_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID, StartTime, Modified, V FROM B_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID, StartTime, Modified, V FROM C_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID, StartTime, Modified, V FROM D_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = query });
        source.BeforeRead = (_, interval, _) => interval == new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0))
            ? HeavyTimeout(interval)
            : Task.CompletedTask;
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(12, writes.Count);
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-1): шматок, що не встиг, вчить синк розміру для своєї гілки — наступний місяць тієї ж гілки
    /// читається одразу шматками не довшими за прочитані, без нового тайм-ауту (кожен тайм-аут на live — 300 с + охолодження 120 с).
    /// </summary>
    /// <remarks>Мутація: без памʼяті розміру — березень знову не встигає цілим і половинами (3 тайм-аути), червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Після_поділу_наступний_місяць_гілки_читається_одразу_шматками()
    {
        var (handler, store, source, _) = Create();
        var timeouts = new List<SyncInterval>();
        source.BeforeRead = (_, interval, _) =>
        {
            if (interval.FromUtc.Month is 2 or 3 && interval.ToUtc - interval.FromUtc > TimeSpan.FromDays(8))
            {
                lock (timeouts)
                {
                    timeouts.Add(interval);
                }

                return HeavyTimeout(interval);
            }

            return Task.CompletedTask;
        };
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(12, writes.Count);
        Assert.Equal(
            [new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0)), new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 15, 0))],
            timeouts);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (AC-5/AC-7; live b67: повтор травня стартував поверх покинутого запиту — пік 7 запитів на PIFD) +
    /// огляд #1171 M1/M2: скасоване читання, що ще ЖИВЕ після скасування (довше за охолодження), не перекривається наступним —
    /// половина стартує лише після його фактичного завершення і не раніше охолодження від тайм-ауту; одночасно — одне читання.
    /// </summary>
    /// <remarks>
    /// Мутації: без очікування завершення покинутого читання — MaxConcurrent 2; без охолодження — gap &lt; 500 мс (читання-сирота
    /// тут коротше за охолодження не буває, тож охолодження перевіряє окремий рядок нижче). Таймінговий: 20/20 локально.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Після_тайм_ауту_наступне_читання_лише_після_завершення_покинутого_і_охолодження()
    {
        var february = new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0));
        var (handler, _, source, _) = Create(options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(100), TimeSpan.Zero)
        {
            TimeoutCooldown = TimeSpan.FromMilliseconds(500),
        });
        var started = new List<(SyncInterval Interval, long At)>();
        long orphanDone = 0;
        source.BeforeRead = async (_, interval, ct) =>
        {
            lock (started)
            {
                started.Add((interval, System.Diagnostics.Stopwatch.GetTimestamp()));
            }

            if (interval == february)
            {
                // Deaf to the cancellation: it lives on after the timeout, longer than the cooldown. Counted from the
                // cancellation itself, or a late timer would find the read already done and nothing would time out.
                await CancelledAsync(ct);
                await Task.Delay(700, CancellationToken.None);
                Interlocked.Exchange(ref orphanDone, System.Diagnostics.Stopwatch.GetTimestamp());
            }
        };

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Single(started, s => s.Interval == february);
        var half = started.Single(s => s.Interval == new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 15, 0)));
        Assert.Equal(1, source.MaxConcurrent);
        Assert.True(half.At >= Interlocked.Read(ref orphanDone), "half started before the abandoned read completed");
        AssertCooldownSinceJanuary(started, half.At);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load: охолодження діє і тоді, коли скасоване читання завершилось одразу (запит AF може жити далі).
    /// </summary>
    /// <remarks>Мутація: без охолодження — половина через ~100 мс. Таймінговий: 20/20 локально.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Після_тайм_ауту_наступне_читання_лише_після_охолодження()
    {
        var february = new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0));
        var (handler, _, source, _) = Create(options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(100), TimeSpan.Zero)
        {
            TimeoutCooldown = TimeSpan.FromMilliseconds(500),
        });
        var started = new List<(SyncInterval Interval, long At)>();
        source.BeforeRead = (_, interval, ct) =>
        {
            lock (started)
            {
                started.Add((interval, System.Diagnostics.Stopwatch.GetTimestamp()));
            }

            return interval == february ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        };

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Single(started, s => s.Interval == february);
        var half = started.Single(s => s.Interval == new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 2, 15, 0)));
        AssertCooldownSinceJanuary(started, half.At);
    }

    /// <summary>
    /// ✎ огляд #1171 M1: скасоване читання не завершилось за межу очікування — синк зупиняється БЕЗ нового запиту (ні половин, ні
    /// наступного місяця) з чесним текстом, а наступний синк того ж джерела, поки воно живе, теж не відкриває запиту.
    /// </summary>
    /// <remarks>
    /// Мутація: черга не памʼятає покинутого читання — другий синк читає лютий поверх живого (MaxConcurrent 2).
    /// ✎ fx-pi-sync-heavy-month-flake: проєкт — з лютого: перед «важким» місяцем немає звичайного, який під навантаженням CI теж
    /// не вкладався б у справжні 100 мс і змінював би кількість читань. Читання лютого — ворота (release), скасування не чує:
    /// покинуте назавжди незалежно від годинника (CI 8c14c24f3: тайм-аут раніше за старт Task.Run давав скасовану задачу без
    /// виклику — «покинутого» не було, лютий ділився, винятку не було; виправлено Task.Run без токена).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Покинуте_читання_понад_межу_зупиняє_синк_без_нового_запиту()
    {
        var february = new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0));
        var fromFebruary = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 2, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [fromFebruary], options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(100), TimeSpan.Zero)
        {
            AbandonLimit = TimeSpan.FromMilliseconds(200),
        });
        var release = new TaskCompletionSource();
        source.BeforeRead = (_, interval, _) => interval == february ? release.Task : Task.CompletedTask; // скасування не чує
        var writes = Capture(store);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal([february], source.Calls.Select((_, i) => source.Interval(i))); // лише лютий — більше нічого
        Assert.Empty(writes);
        Assert.Contains("скасоване читання джерела не завершилось за", error.Message, StringComparison.Ordinal);
        Assert.Contains("нового запиту не відкрито", error.Message, StringComparison.Ordinal);
        Assert.Contains("нічого не записано; повтор почне з першого місяця", error.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));
        Assert.Single(source.Calls);
        Assert.Equal(1, source.MaxConcurrent);

        release.SetResult();
    }

    /// <summary>
    /// ✎ debts-1216-pi (live 16.12, потік 16: два сеанси PIFD на одне джерело): синк скасовано ЗЗОВНІ, поки читання джерела живе
    /// (драйвер не чує SQLCancel), — наступний синк того ж джерела не відкриває новий запит поверх живого, а чекає його до межі
    /// і зупиняється без запиту.
    /// </summary>
    /// <remarks>Мутація: не памʼятати покинуте при зовнішньому скасуванні — другий синк читає лютий поверх живого (2 виклики, MaxConcurrent 2).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Зовнішнє_скасування_синку_не_дає_наступному_запиту_накластися_на_живе_читання()
    {
        var february = new SyncInterval(Utc(2026, 2, 1, 0), Utc(2026, 3, 1, 0));
        var fromFebruary = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 2, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, _, source, _) = Create(links: [fromFebruary], options: new CalcSubjectSyncOptions(TimeSpan.FromMinutes(5), TimeSpan.Zero)
        {
            AbandonLimit = TimeSpan.FromMilliseconds(200),
        });
        var release = new TaskCompletionSource();
        var reading = new TaskCompletionSource();
        source.BeforeRead = (_, interval, _) =>
        {
            reading.TrySetResult();
            return interval == february ? release.Task : Task.CompletedTask; // скасування не чує
        };
        using var cancel = new CancellationTokenSource();

        var first = handler.SyncAsync(SubjectId, null, cancel.Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Single(source.Calls);
        Assert.Equal(1, source.MaxConcurrent);
        Assert.Contains("нового запиту не відкрито", error.Message, StringComparison.Ordinal);

        release.SetResult();
    }

    /// <summary>
    /// ✎ огляд #1171 L1 (регрес LOW огляду fb14c5c18): задовгий ID джерела порівнюється з нашим у тій самій (обрізаній) формі —
    /// подія «наша», місяць іде дельтою зі знаком, а не повним читанням без знаку щосинку.
    /// </summary>
    /// <remarks>Мутація: порівнювати необрізані ID — місяць читається повним запитом без знаку.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Задовгий_ID_події_вважається_нашим_у_обрізаній_формі()
    {
        var (handler, store, source, _) = Create();
        var longId = new string('X', CalcSubjectSourceRow.MaxEventIdLength + 10);
        var ours = longId[..CalcSubjectSourceRow.MaxEventIdLength];
        source.Rows = [[longId, Utc(2026, 3, 1, 0), Utc(2026, 3, 2, 0), 1m]];
        WithWatermark(store);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead(ours, ours, Utc(2026, 3, 1, 0), 202603, "x")]);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.All(source.RowCalls, c => Assert.Equal("SELECT * FROM View_A WHERE Modified", c.Fallback));
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (AC-2): тайм-аут ПЕРШОГО місяця — текст каже правду: нічого не записано, повтор почне з першого
    /// місяця (а не «записане лишається, повтор продовжить із цього шматка»).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Тайм_аут_першого_місяця_чесно_каже_що_нічого_не_записано()
    {
        var (handler, store, source, _) = Create(options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(100), TimeSpan.Zero));
        source.BeforeRead = (_, _, ct) => Task.Delay(Timeout.Infinite, ct);
        var writes = Capture(store);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Empty(writes);
        Assert.Contains("нічого не записано; повтор почне з першого місяця", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("лишається", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (AC-6): місяці після «зараз + доба» не читає ні звірка, ні дельта; рядок майбутнього місяця, якого
    /// немає в прочитаному, не видаляється (його місяць не читався), а зниклий рядок минулого місяця — видаляється.
    /// </summary>
    /// <remarks>Мутація: звірка по інтервалу проєкту без обрізання до «зараз + доба» — видаляється й майбутній рядок.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Майбутні_місяці_не_читаються_і_їхні_рядки_не_видаляються()
    {
        var years = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [years]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([years]), Utc(2026, 1, 1, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows = [["E1", Utc(2026, 3, 1, 0), Utc(2026, 3, 2, 0), 1m]];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", Utc(2026, 3, 1, 0), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", Utc(2026, 5, 1, 0), 202605, "x"),
            new CalcSubjectRowHead("F1", "F1", Utc(2027, 3, 1, 0), 202703, "x"),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.All(source.Calls, c => Assert.True((DateTime)c.Parameters["PeriodEnd"]! <= Now + SyncChunks.FutureMargin));
        Assert.Equal(12, source.IdCalls.Count);
        Assert.Equal(["E9"], writes.SelectMany(w => w.DeleteKeys));
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (live b67: UNION ALL 4 вʼюх — 4 паралельні запити AF на PIFD): гілки власного запиту читаються ПО
    /// ОДНІЙ, у порядку запиту, без ORDER BY і «;»; результати разом — як результат цілого запиту (імена колонок першої гілки).
    /// </summary>
    /// <remarks>Мутація: без поділу на гілки — 12 читань цілим текстом, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Гілки_UNION_ALL_читаються_по_одній()
    {
        const string query = "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM A_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID, StartTime, Modified, V FROM B_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID, StartTime, Modified, W FROM C_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd ORDER BY StartTime;";
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = query });
        source.BeforeRead = (_, _, ct) => Task.Delay(2, ct);
        source.RowsByQuery = q => q!.Contains("B_V", StringComparison.Ordinal) ? [["B1", Utc(2026, 4, 2, 0), null, 2m]]
            : q.Contains("C_V", StringComparison.Ordinal) ? [["C1", Utc(2026, 4, 3, 0), null, 3m]]
            : [["A1", Utc(2026, 4, 1, 0), null, 1m]];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(36, source.Calls.Count);
        Assert.Equal(1, source.MaxConcurrent);
        Assert.Equal(
            [
                "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM A_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
                "SELECT ID, StartTime, Modified, V FROM B_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
                "SELECT ID, StartTime, Modified, W FROM C_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            ],
            source.Calls.Take(3).Select(c => c.Fallback));
        Assert.Equal(["A1", "B1", "C1"], writes[3].Upserts.Select(u => u.EventId));
    }

    /// <summary>✎ fx-calc-streams-live-ready (AC-2): результат запиту без колонки ID потоку — синк невдалий, нічого не видалено.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-2")]
    public async Task Без_колонки_ID_потоку_в_запиті_синк_невдалий_і_нічого_не_видаляє()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = null; // читання повних рядків — їхній результат без колонки ID
        source.Columns = ["ID", "StartTime", "Modified", "Value"];
        source.Rows = [["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), null, 1m]];

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal(CalcSubjectSyncHandler.ColumnMissingKey, error.Details!["messageKey"]);
        await store.DidNotReceiveWithAnyArgs().CommitSyncAsync(default!, default);
        await store.Received(1).RecordSyncFailureAsync(SubjectId, Arg.Any<string>(), Now, Arg.Any<CancellationToken>());
    }

    /// <summary>✎ fx-calc-streams-live-ready (AC-1): без власного запиту — типовий запит вʼюхи (дельта — з фільтром водяного знаку).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_власного_запиту_типовий_запит_вʼюхи()
    {
        var (handler, store, source, _) = Create();
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026]), Now, null, null, "Succeeded", 0, 0, 0, 0, 0, null));

        await handler.SyncAsync(SubjectId, null, default);

        Assert.All(source.RowCalls, c => Assert.Equal("SELECT * FROM View_A WHERE Modified", c.Fallback));
        Assert.Equal(12, source.RowCalls.Count);
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: місячні шматки ріжуться на межі місяця МІСЦЕВОГО часу обʼєкта — подія 01.02 00:30 Атирау
    /// (31.01 19:30Z) читається лютневим запитом і лягає в лютий, 31.01 23:30 Атирау — січневим.
    /// </summary>
    /// <remarks>Мутація: межі місяців UTC — червоніють межі запитів і склад записів.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Шматки_ріжуться_на_межі_місяця_місцевого_часу_обʼєкта()
    {
        var site = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [site]);
        source.Rows =
        [
            ["E1", new DateTime(2026, 1, 31, 18, 30, 0, DateTimeKind.Utc), null, 1m],
            ["E2", new DateTime(2026, 1, 31, 19, 30, 0, DateTimeKind.Utc), null, 2m],
        ];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(new SyncInterval(Utc(2025, 12, 31, 19), Utc(2026, 1, 31, 19)), source.RowInterval(0));
        Assert.Equal(new SyncInterval(Utc(2026, 1, 31, 19), Utc(2026, 2, 28, 19)), source.RowInterval(1));
        Assert.Equal(source.RowInterval(1), source.Interval(1)); // звірка — тими самими місяцями
        var january = Assert.Single(writes[0].Upserts);
        var february = Assert.Single(writes[1].Upserts);
        Assert.Equal(("E1", 202601), (january.RowKey, january.PeriodKey));
        Assert.Equal(("E2", 202602), (february.RowKey, february.PeriodKey));
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: діапазон проєкту до 2029 читається лише до «зараз + доба»; підпис діапазону — повний (не
    /// залежить від дати синку, тож водяний знак не скидається щодня).
    /// </summary>
    /// <remarks>Мутація: кінець — кінець проєкту — червоніють кількість і кінець запитів.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Кінець_читання_обрізано_до_зараз_а_не_до_кінця_проєкту()
    {
        var years = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 1, 1), new DateOnly(2029, 6, 17), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [years]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(12, source.Calls.Count);
        Assert.Equal(Now + SyncChunks.FutureMargin, source.RowInterval(^1).ToUtc);
        Assert.All(source.Calls.Select((_, i) => source.Interval(i)), i => Assert.True(i.ToUtc <= Now + SyncChunks.FutureMargin));

        // ✎ integ-pi-sync-live-load (DESIGN fx-pi-sync-reconcile-24-months): звірка ID — за весь період проєкту ДО «зараз + доба»
        // (майбутніх подій у джерелі немає; live b67 — 12 майбутніх місяців по ~200 с кожен).
        Assert.Equal(Sig([years]), writes[^1].RangeSignature);
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: збій посередині лишає записані місяці; повтор продовжує з невдалого місяця тим самим знаком
    /// дельти, з яким синк почався (а не проміжним), і лише з останнім місяцем пише чистий підпис і новий знак.
    /// </summary>
    /// <remarks>
    /// Мутації: без продовження (завжди з першого місяця) — червоніє перший запит повтору; дельта від проміжного знаку — губиться E3.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Збій_посередині_зберігає_записане_і_повтор_продовжує_з_невдалого_місяця()
    {
        var (handler, store, source, _) = Create();
        var signature = Sig([Project2026]);
        var start = Utc(2026, 1, 1, 0);
        source.Rows =
        [
            ["E1", Utc(2026, 2, 10, 0), Utc(2026, 2, 11, 0), 1m],
            ["E3", Utc(2026, 6, 5, 0), Utc(2026, 2, 5, 0), 3m], // змінено після знаку синку, але раніше за проміжний знак
        ];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", Utc(2026, 2, 10, 0), 202602, "x"),
            new CalcSubjectRowHead("E3", "E3", Utc(2026, 6, 5, 0), 202606, "x"),
        ]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, start, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var failing = true;
        source.BeforeRead = (query, interval, _) => failing && query != IdText && interval.FromUtc.Month == 4
            ? throw new InvalidOperationException("Command timeout has expired")
            : Task.CompletedTask;
        var writes = Capture(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal(3, writes.Count); // січень, лютий, березень записано
        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        var progress = SyncProgress.Parse(writes[^1].RangeSignature, signature);
        Assert.Equal(new SyncProgress(Utc(2026, 4, 1, 0), start), progress);
        Assert.Equal(Utc(2026, 2, 11, 0), writes[^1].Watermark);
        await store.Received(1).RecordSyncFailureAsync(SubjectId, Arg.Any<string>(), Now, Arg.Any<CancellationToken>());

        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            writes[^1].RangeSignature, writes[^1].Watermark, null, null, "Failed", 0, 0, 0, 0, 0, null));
        failing = false;
        source.Calls.Clear();
        writes.Clear();

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(Utc(2026, 4, 1, 0), source.RowInterval(0).FromUtc);
        Assert.Equal(9, source.RowCalls.Count);

        // ✎ integ-pi-sync-live-load (AC-1; live b67: повтор починав звірку з січня і ніколи не доходив до запису): записані місяці
        // не перечитуються й звіркою; переліку їхніх ID немає, тож видалення відкладено до наступного повного синку.
        Assert.Equal(9, source.IdCalls.Count);
        Assert.Equal(Utc(2026, 4, 1, 0), (DateTime)source.IdCalls[0].Parameters["PeriodStart"]!);
        Assert.Equal(["E3"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Equal(signature, writes[^1].RangeSignature);
        Assert.Equal(Utc(2026, 2, 11, 0), writes[^1].Watermark);
        Assert.False(writes[^1].Reconciled);
        Assert.Contains("deferred to the next full sync", writes[^1].Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ огляд #1139 HIGH: подія з майбутнім часом (10.01) і раннім часом зміни (01.12) не читається, доки її час за межею
    /// «зараз + доба», а водяний знак тим часом рухається далі. Коли вона стає видимою, її зміна раніша за знак — але рядка в
    /// нас немає, тож він іде в дельту; наявний незмінений до знаку рядок — ні.
    /// </summary>
    /// <remarks>Мутація: дельта лише за часом зміни — E1 губиться.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Новий_рядок_зі_зміною_раніше_за_водяний_знак_потрапляє_в_дельту()
    {
        var (handler, store, source, _) = Create();
        var signature = Sig([Project2026]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, Utc(2026, 12, 5, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows =
        [
            ["E1", Utc(2026, 12, 10, 6), Utc(2026, 12, 1, 0), 1m], // щойно стала видимою, змінена до знаку, у нас її немає
            ["E2", Utc(2026, 3, 1, 0), Utc(2026, 3, 2, 0), 2m],    // є в нас, змінена до знаку
        ];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead("E2", "E2", Utc(2026, 3, 1, 0), 202603, "x")]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
    }

    /// <summary>
    /// ✎ огляд #1139 MED: багатодобова подія з добовими рядками в березні й квітні — березневе читання не видаляє її квітневий
    /// рядок як «зниклий слот».
    /// </summary>
    /// <remarks>Мутація: «зниклі слоти» по всіх наших рядках події, а не лише цього місяця — квітневий рядок видаляється.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядки_події_в_іншому_місяці_не_видаляються_як_зниклі_слоти()
    {
        var (handler, store, source, _) = Create(subject: Subject with { KeyColumns = ["EventId", "StartTime"] });
        source.Rows = [["EV", Utc(2026, 3, 31, 0), null, 1m], ["EV", Utc(2026, 4, 1, 0), null, 2m]];
        var writes = Capture(store);
        await handler.SyncAsync(SubjectId, null, default);
        var first = writes.SelectMany(w => w.Upserts).ToList();
        Assert.Equal(2, first.Select(u => u.RowKey).Distinct().Count());

        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([.. first.Select(u => new CalcSubjectRowHead(u.RowKey, u.EventId, u.SourceTime, u.PeriodKey, "x"))]);
        writes.Clear();
        await handler.SyncAsync(SubjectId, null, default);

        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Equal(2, writes.SelectMany(w => w.Upserts).Count());
    }

    /// <summary>
    /// ✎ огляд #1139 LOW: після тайм-ауту місяця черга джерела тримається, доки скасоване читання не завершиться — наступний синк
    /// джерела не стартує поверх ще живого запиту.
    /// </summary>
    /// <remarks>Мутація: без очікування покинутого читання — синк відмовляє, поки читання ще йде.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Після_тайм_ауту_черга_тримається_до_завершення_покинутого_читання()
    {
        // From February: no ordinary read before it that a busy machine could push over the 100 ms.
        var fromFebruary = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 2, 1), new DateOnly(2026, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, _, source, _) = Create(links: [fromFebruary], options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(100), TimeSpan.Zero));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeRead = async (_, interval, ct) =>
        {
            if (interval.FromUtc.Month == 2)
            {
                await CancelledAsync(ct);
                cancelled.TrySetResult();
                await release.Task; // deaf to the cancellation until the test lets it end
            }
        };

        var sync = handler.SyncAsync(SubjectId, null, default);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The sync waits for the read it has given up: it neither ends nor opens the next one (the half of the month).
        // (Exactly TimeoutException: of this wait, not of the sync.)
        await Assert.ThrowsAsync<TimeoutException>(() => sync.WaitAsync(TimeSpan.FromMilliseconds(250)));
        Assert.Single(source.Calls);

        release.SetResult();
        await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => sync);
        Assert.Equal(1, source.MaxConcurrent);
    }

    /// <summary>
    /// A read that ran out of time is not a success because it ends in the moment it is cancelled, whichever is seen first: it may
    /// hold a part of the rows, and the rest would be taken as deleted in the source.
    /// </summary>
    /// <remarks>
    /// The order is forced. Read first: callbacks of a token run last registered first, so this one runs before the wait gives up, and
    /// it holds the cancellation until the read has ended. Wait first: the read ends only when the wait has been given up.
    /// Mutation: without the look at the token after the wait - the first case writes the day.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-flaky-subject-sync-timeout")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_read_that_ends_when_it_is_cancelled_is_not_a_success(bool readIsSeenFirst)
    {
        // One day: it is not split, so there is one read and one timeout.
        var oneDay = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 1), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [oneDay], options: new CalcSubjectSyncOptions(TimeSpan.FromMilliseconds(600), TimeSpan.Zero));
        source.BeforeRead = async (_, _, ct) =>
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (readIsSeenFirst)
            {
                await Task.Delay(100, CancellationToken.None);
                _ = ct.Register(() =>
                {
                    ended.TrySetResult();
                    Thread.Sleep(300);
                });
            }
            else
            {
                _ = ct.Register(() => Task.Delay(300, CancellationToken.None).ContinueWith(_ => ended.TrySetResult(), TaskScheduler.Default));
            }

            await ended.Task;
        };
        // The read brings one of the two events that are stored: a part of the interval, with no sign that it is a part.
        var (start, end) = (Utc(2026, 2, 1, 3), Utc(2026, 2, 1, 4));
        source.Rows = [["E1", start, end, 1m]];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectRowHead("E1", "E1", start, 202602, "x"), new CalcSubjectRowHead("E2", "E2", start, 202602, "x")]);
        var writes = Capture(store);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        // Nothing is written and nothing deleted; the state of the stream does not move, so the next sync reads the interval again.
        Assert.NotEmpty(source.Calls);
        Assert.Empty(writes);

        // The person sees that the source did not answer in time, and what happens next.
        var message = (string)error.Details![CalcSubjectSyncHandler.StateMessageDetail]!;
        Assert.Contains("extcalc.syncTimeout.restart", message, StringComparison.Ordinal);
        await store.Received(1).RecordSyncFailureAsync(SubjectId, message, Now, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A driver that never returns from its cancel call (review of #1533, H1): it runs inside the cancellation of the token, so nothing
    /// that waits for the token alone is ever released. The sync still ends, and so does a sync a person cancels.
    /// </summary>
    /// <remarks>Mutation: the wait on the token only - the test ends by its own limit.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-flaky-subject-sync-timeout")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_call_that_never_returns_does_not_hold_the_sync(bool cancelledByPerson)
    {
        var oneDay = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 1), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(
            links: [oneDay],
            options: new CalcSubjectSyncOptions(cancelledByPerson ? TimeSpan.FromMinutes(10) : TimeSpan.FromMilliseconds(400), TimeSpan.Zero)
            {
                CancelGrace = TimeSpan.FromMilliseconds(200),
                AbandonLimit = TimeSpan.FromMilliseconds(100),
            });
        var driver = new ManualResetEventSlim(false); // not disposed: the threads that wait for it end after the test
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeRead = async (_, _, ct) =>
        {
            await Task.Delay(100, CancellationToken.None); // registered after the wait of the sync, so it runs before it
            // On a slow machine the limit may have passed by now: the call then runs right here, so it has to tell of the reading itself.
            _ = ct.Register(() =>
            {
                reading.TrySetResult();
                driver.Wait();
            });
            reading.TrySetResult(); // not before the registration: the person cancels as soon as it is told
            await Task.Run(() => driver.Wait(), CancellationToken.None); // deaf to the cancellation on purpose
        };
        var writes = Capture(store);
        using var person = new CancellationTokenSource();
        try
        {
            var sync = handler.SyncAsync(SubjectId, null, person.Token);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (cancelledByPerson)
            {
                _ = Task.Run(person.Cancel);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            else
            {
                await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => sync.WaitAsync(TimeSpan.FromSeconds(30)));
            }

            Assert.Empty(writes);
        }
        finally
        {
            driver.Set();
        }
    }

    /// <summary>
    /// The same for a query that is read by whole intervals (review of #1533, M1): the list of IDs that decides what is deleted, and the
    /// read of the changes after it. A part of either is not the interval.
    /// </summary>
    /// <remarks>Mutation: either read past the common method - its case waits without an end, and the limit of 30 s makes it red.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "fx-flaky-subject-sync-timeout")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_whole_interval_that_was_not_read_in_time_deletes_nothing(int lateRead)
    {
        var oneDay = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 1), "UTC", 0, 0, 0, []);
        var subject = Subject with { SourceQuery = WholeQuery };
        var (handler, store, source, _) = Create(
            links: [oneDay], subject: subject,
            options: new CalcSubjectSyncOptions(TimeSpan.FromSeconds(1), TimeSpan.Zero));
        var start = Utc(2026, 2, 1, 3);
        source.Rows = lateRead == 1 ? [Row("E1", start)] : [Row("E1", start), Row("E2", start)];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectRowHead("E1", "E1", start, 202602, "x"), new CalcSubjectRowHead("E2", "E2", start, 202602, "x")]);
        if (lateRead == 2)
        {
            // With a watermark the changes are read apart from the IDs.
            store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
                Sig([oneDay], subject: subject), Utc(2026, 1, 1, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        }

        var reads = 0;
        source.BeforeRead = (_, _, ct) => Interlocked.Increment(ref reads) == lateRead ? CancelledAsync(ct) : Task.CompletedTask;
        var writes = Capture(store);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(
            () => handler.SyncAsync(SubjectId, null, default).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(lateRead, source.Calls.Count);
        Assert.Empty(writes);
        var message = (string)error.Details![CalcSubjectSyncHandler.StateMessageDetail]!;
        Assert.Contains("extcalc.syncTimeout.whole", message, StringComparison.Ordinal);
        await store.Received(1).RecordSyncFailureAsync(SubjectId, message, Now, Arg.Any<CancellationToken>());
    }

    /// <summary>✎ integ-pi-sync-chunked: місяць, що не прочитався за тайм-аут шматка, — синк невдалий, записане лишається.</summary>
    /// <remarks>Мутація: без переведення скасування за тайм-аутом у TimeoutException — невдачу не записано.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Місяць_довший_за_тайм_аут_шматка_зупиняє_синк_без_втрати_записаного()
    {
        // January has to fit: a second is enough for a read that answers at once, also on a busy machine.
        var (handler, store, source, _) = Create(options: new CalcSubjectSyncOptions(TimeSpan.FromSeconds(1), TimeSpan.Zero));
        source.BeforeRead = (query, interval, ct) => query != IdText && interval.FromUtc.Month == 2 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        var writes = Capture(store);

        var error = await Assert.ThrowsAsync<Ecr.Application.Errors.SourceReadTimeoutException>(() => handler.SyncAsync(SubjectId, null, default));
        Assert.Equal(Ecr.Domain.Errors.ErrorCodes.SourceUnavailable, error.ErrorCode);

        var progress = SyncProgress.Parse(Assert.Single(writes).RangeSignature, Sig([Project2026]));
        Assert.Equal(Utc(2026, 2, 1, 0), progress!.DoneUntilUtc);
        // ✎ integ-pi-sync-b71 (AC-2): у стан — конверт ключа каталогу (текст мовою читача), а не український текст винятку.
        await store.Received(1).RecordSyncFailureAsync(
            SubjectId, (string)error.Details![CalcSubjectSyncHandler.StateMessageDetail]!, Now, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: синки двох потоків ОДНОГО джерела не читають джерело одночасно — другий чекає першого.
    /// </summary>
    /// <remarks>Мутація: без черги джерела — два читання одночасно.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Один_синк_за_раз_на_джерело()
    {
        var (handler, _, source, _) = Create();
        source.BeforeRead = (_, _, ct) => Task.Delay(5, ct);

        await Task.WhenAll(handler.SyncAsync(SubjectId, null, default), handler.SyncAsync(SubjectId + 1, null, default));

        Assert.Equal(24, source.Calls.Count); // ✎ integ-pi-sync-live-load: без знаку — одне читання на місяць (ID з нього ж)
        Assert.Equal(1, source.MaxConcurrent);
    }

    /// <summary>
    /// ✎ integ-pi-sync-chunked: ID-звірка — по проєкту на всіх прочитаних місяцях, не по місяцю: травень, у якому зникли всі
    /// події, не вважається «порожнім читанням» (E9 видаляється), а подія, що переїхала з травня в березень, не видаляється.
    /// </summary>
    /// <remarks>Мутація: звірка кожного місяця окремо — E9 пропущено запобіжником «джерело порожнє».</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Звірка_видалень_через_межі_місяців()
    {
        var (handler, store, source, _) = Create();
        source.Rows =
        [
            ["M1", Utc(2026, 3, 1, 0), null, 1m],
            ["MV", Utc(2026, 3, 20, 0), null, 2m], // у нас — травень
        ];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("M1", "M1", Utc(2026, 3, 1, 0), 202603, "x"),
            new CalcSubjectRowHead("MV", "MV", Utc(2026, 5, 3, 0), 202605, "x"),
            new CalcSubjectRowHead("E9", "E9", Utc(2026, 6, 1, 0), 202606, "x"),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E9"], writes.SelectMany(w => w.DeleteKeys));
        Assert.Contains("MV", writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.True(writes[^1].Reconciled);
        Assert.Equal(0, writes.Sum(w => w.SkippedDeletes));
    }

    /// <summary>
    /// ✎ огляд fb14c5c18 MED: відома подія переїхала з березня в січень наступного року — за межу «зараз + доба», а її час зміни
    /// раніший за водяний знак. Старий березневий слот видаляється (ID події є в джерелі, але не в березні), а коли січень настає —
    /// рядок приходить, хоч подія «відома» (у січні нашого рядка немає).
    /// </summary>
    /// <remarks>Мутації: «відома» — за всіма нашими рядками, а не рядками шматка — січневий рядок не приходить; без видалення
    /// переїзду — березневий слот лишається привидом.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Відома_подія_що_переїхала_за_межу_зараз_приходить_коли_її_місяць_настає_а_старий_слот_зникає()
    {
        var years = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31), "UTC", 0, 0, 0, []);
        var clockNow = Now;
        var (handler, store, source, _) = Create(links: [years], subject: Subject with { KeyColumns = ["EventId", "StartTime"] }, now: () => clockNow);
        source.Rows = [["E1", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0), 1m]];
        var writes = Capture(store);
        await handler.SyncAsync(SubjectId, null, default);
        var old = Assert.Single(writes.SelectMany(w => w.Upserts));
        IReadOnlyList<CalcSubjectRowHead> heads = [new CalcSubjectRowHead(old.RowKey, old.EventId, old.SourceTime, old.PeriodKey, "x")];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(_ => heads);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([years]), Utc(2026, 12, 1, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows = [["E1", Utc(2027, 1, 10, 0), Utc(2026, 11, 1, 0), 2m]]; // переїхала; зміна — раніше за знак

        writes.Clear();
        await handler.SyncAsync(SubjectId, null, default);
        var deleted = writes.SelectMany(w => w.DeleteKeys).ToList();
        heads = [.. heads.Where(h => !deleted.Contains(h.RowKey))];
        clockNow = Utc(2027, 1, 11, 0);
        await handler.SyncAsync(SubjectId, null, default);

        Assert.Contains(old.RowKey, writes.SelectMany(w => w.DeleteKeys));
        var moved = Assert.Single(writes.SelectMany(w => w.Upserts));
        Assert.Equal(("E1", 202701), (moved.EventId, moved.PeriodKey));
    }

    /// <summary>
    /// ✎ огляд fb14c5c18 MED: відома подія (наш березневий рядок лишається) отримала НОВИЙ рядок у січні наступного року зі
    /// зміною, ранішою за водяний знак. Коли січень настає, рядок приходить: подія «відома» лише в березні, у січні нашого
    /// рядка немає — січень читається без знаку.
    /// </summary>
    /// <remarks>Мутація: «відома» — за всіма нашими рядками — січневий рядок пропущено фільтром знаку.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Новий_майбутній_рядок_відомої_події_приходить_коли_його_місяць_настає()
    {
        var years = new CalcSubjectProjectLink(1, "PX", new DateOnly(2026, 1, 1), new DateOnly(2027, 12, 31), "UTC", 0, 0, 0, []);
        var (handler, store, source, _) = Create(
            links: [years], subject: Subject with { KeyColumns = ["EventId", "StartTime"] }, now: () => Utc(2027, 1, 11, 0));
        source.Rows = [["EV", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0), 1m]];
        var writes = Capture(store);
        await handler.SyncAsync(SubjectId, null, default);
        var march = Assert.Single(writes.SelectMany(w => w.Upserts));
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead(march.RowKey, march.EventId, march.SourceTime, march.PeriodKey, march.ValuesHash)]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([years]), Utc(2026, 12, 1, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows = [["EV", Utc(2026, 3, 5, 0), Utc(2026, 3, 6, 0), 1m], ["EV", Utc(2027, 1, 10, 0), Utc(2026, 11, 1, 0), 2m]];

        writes.Clear();
        await handler.SyncAsync(SubjectId, null, default);

        var january = Assert.Single(writes.SelectMany(w => w.Upserts));
        Assert.Equal(("EV", 202701), (january.EventId, january.PeriodKey));
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
    }

    private static DateTime Utc(int year, int month, int day, int hour) => new(year, month, day, hour, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// ✎ integ-pi-sync-own-query: чистий підпис стану синку, як його будує синк (<see cref="SyncSignature"/>): діапазон + мітка UTC
    /// транспорту + відбиток конфігурації потоку підробки (вʼюха <c>View_A</c>, колонка діапазону <c>StartTime</c>).
    /// </summary>
    private static string Sig(
        IReadOnlyList<CalcSubjectProjectLink> links, CalcSubjectInfo? subject = null, bool utc = false, string? overrideStamp = null,
        CalcSubjectStreamSettings? stream = null)
        => SyncSignature.Build(
            SyncRange.Union(links),
            utc,
            SyncSignature.ConfigHash(new CalcSubjectStreamConfig(subject ?? Subject, "View_A", stream ?? Stream, [], links), "StartTime", overrideStamp));

    /// <summary>
    /// ✎ project-window (етап 4b, §7.2): під новими правилами потоків місяць рядка — місцевий час ПОЧАТКУ події (колонка
    /// діапазону), а колонка дати лишається датою «станом на» (<c>RowDate</c>, <c>LocalDate</c>). Подія через північ 31.12
    /// (початок 23:30 місцевого, колонка дати — день кінця) цілком у грудні року початку; під старими правилами той самий
    /// рядок, як і доти, — у місяці колонки дати.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): у <see cref="StreamOwner.RowPeriodKey"/> завжди старе правило — червоний випадок <c>true</c>;
    /// завжди нове — червоний <c>false</c>; місяць початку за UTC замість місцевого — червоний «місцевий початок 1 січня».
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true, 202612)]
    [InlineData(false, 202701)]
    public async Task Місяць_рядка_під_новими_правилами_за_місцевим_початком_події_а_не_колонкою_дати(bool enforced, int expected)
    {
        var p2026 = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 45, 0, 0, [])
        {
            Enforced = enforced,
        };
        var (handler, store, source, _) = Create(
            links: [p2026], subject: Subject with { DateColumn = "EndTime" }, now: () => new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc));
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "EndTime"];
        var start = new DateTime(2026, 12, 31, 18, 30, 0, DateTimeKind.Utc);   // 31.12 23:30 Атирау
        var end = new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc);      // 01.01 01:00 Атирау
        source.Rows = [["E1", start, null, 1m, end]];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var row = writes.SelectMany(w => w.Upserts).Single(u => u.RowKey == "E1");
        Assert.Equal(expected, row.PeriodKey);

        // Дата «станом на» — колонка дати, за будь-яких правил.
        Assert.Equal(((DateTime?)new DateTime(2027, 1, 1), (DateTime?)new DateTime(2027, 1, 1)), (row.RowDate, row.LocalDate));
    }

    /// <summary>
    /// ✎ project-window (етап 4b): початок 31.12 19:30 UTC — це вже 1 січня 00:30 місцевого: під новими правилами рядок у січні
    /// (місцевий час, не UTC), хоч колонка дати каже «грудень».
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Місяць_рядка_під_новими_правилами_рахується_в_місцевому_часі_початку()
    {
        var p2026 = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 45, 0, 0, [])
        {
            Enforced = true,
        };
        var p2027 = new CalcSubjectProjectLink(2, "P27", new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31), "Asia/Atyrau", 45, 0, 0, [])
        {
            Enforced = true,
        };
        var (handler, store, source, _) = Create(
            links: [p2026, p2027], subject: Subject with { DateColumn = "Day" }, now: () => new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc));
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "Day"];
        source.Rows = [["E1", new DateTime(2026, 12, 31, 19, 30, 0, DateTimeKind.Utc), null, 1m, "2026-12-31"]];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var row = writes.SelectMany(w => w.Upserts).Single(u => u.RowKey == "E1");
        Assert.Equal((202701, (DateTime?)new DateTime(2026, 12, 31)), (row.PeriodKey, row.RowDate));
    }

    /// <summary>
    /// ✎ project-window (етап 4b): джерело, що вже віддає місцевий час (SQL), під новими правилами не зсувається вдруге —
    /// подія 31.01 22:00 лишається в січні.
    /// </summary>
    /// <remarks>Мутація: переведення початку в пояс для будь-якого транспорту — лютий, червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Місяць_рядка_джерела_місцевого_часу_під_новими_правилами_без_другого_зсуву()
    {
        var atyrau = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, [])
        {
            Enforced = true,
        };
        var (handler, store, source, _) = Create(links: [atyrau], subject: Subject with { DateColumn = "Day", Transport = ExternalTransport.Sql });
        source.Transport = ExternalTransport.Sql;
        source.Columns = ["EventId", "StartTime", "Modified", "Value", "Day"];
        source.Rows = [["E1", new DateTime(2026, 1, 31, 22, 0, 0), null, 1m, new DateTime(2026, 2, 1)]];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var row = writes.SelectMany(w => w.Upserts).Single(u => u.RowKey == "E1");
        Assert.Equal((202601, (DateTime?)new DateTime(2026, 2, 1)), (row.PeriodKey, row.RowDate));
    }

    /// <summary>
    /// ✎ project-window (етап 4c, §7.4): місяць, чий власник поза вікном проєкту, заморожено — змінений рядок не пишеться,
    /// зникла подія не видаляється, обидві лише фіксуються розбіжністю потоку «після закриття вікна»; прогін не ставиться.
    /// Той самий проєкт під старими правилами — як доти: запис і видалення.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): у обробнику лишити погоджені замість «заморожено» — червоний випадок <c>true</c>; заморожувати
    /// без огляду на <c>Enforced</c> — червоний <c>false</c>; не перекласифіковувати розбіжності — червоні причина й вид.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Місяць_власника_поза_вікном_проєкту_заморожено_лише_під_новими_правилами(bool enforced)
    {
        var closed = Project2026 with { Enforced = enforced, WindowEndsAtUtc = Now.AddDays(-1) };
        var (handler, store, source, _) = Create(links: [closed]);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc), 202606, "x"),
            new CalcSubjectRowHead("E2", "E2", new DateTime(2026, 6, 6, 0, 0, 0, DateTimeKind.Utc), 202606, "x"),
        ]);
        source.Rows =
        [
            ["E1", new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc), 7m],
            ["E3", new DateTime(2026, 7, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc), 1m],
        ];
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        var conflicts = writes.SelectMany(w => w.Conflicts).OrderBy(c => c.RowKey, StringComparer.Ordinal).ToList();
        if (!enforced)
        {
            Assert.Equal(["E1", "E3"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey).Order());
            Assert.Equal(["E2"], writes.SelectMany(w => w.DeleteKeys));
            Assert.Empty(conflicts);
            Assert.Equal([202606, 202607], result.EnqueuedPeriods);
            Assert.All(writes, w => Assert.Empty(w.Freeze!.WindowClosed));
            return;
        }

        Assert.Empty(writes.SelectMany(w => w.Upserts));
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Empty(writes.SelectMany(w => w.ChangedPeriods ?? []));
        Assert.Equal(
            [
                new CalcSubjectSyncConflict("E1", 202606, StreamFreeze.ChangedAfterWindowReason) { StreamIssueKind = CalcSubjectIssue.SourceChangedAfterWindowKind },
                new CalcSubjectSyncConflict("E2", 202606, StreamFreeze.MissingAfterWindowReason) { StreamIssueKind = CalcSubjectIssue.SourceChangedAfterWindowKind },
                new CalcSubjectSyncConflict("E3", 202607, StreamFreeze.ChangedAfterWindowReason) { StreamIssueKind = CalcSubjectIssue.SourceChangedAfterWindowKind },
            ],
            conflicts);
        Assert.Empty(result.EnqueuedPeriods);
        Assert.All(writes, w => Assert.Equal(12, w.Freeze!.WindowClosed.Count));
    }

    /// <summary>
    /// ✎ project-window (етап 4c, рішення 14-D): архівний проєкт під новими правилами поза синхронізацією — його інтервал не
    /// читається й не звіряється; рядок архівного місяця, який дістає запас читання сусіднього року, не чіпається і
    /// розбіжністю не стає. Під старими правилами архівний проєкт читається, як доти.
    /// </summary>
    /// <remarks>Мутація (локально): читати всі прив'язки (без <c>StreamFreeze.Readable</c>) — червоні межі читань.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Архівний_проєкт_під_новими_правилами_не_читається_і_його_рядки_не_чіпаються(bool enforced)
    {
        var archived = new CalcSubjectProjectLink(1, "P25", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "UTC", 0, 0, 0, [])
        {
            Enforced = enforced,
            Archived = true,
        };
        var open = new CalcSubjectProjectLink(2, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 10, 0, [])
        {
            Enforced = enforced,
        };
        var (handler, store, source, _) = Create(links: [archived, open]);

        // D1 — грудень 2025 у запасі читання 2026-го (10 днів до початку): у нас «x», у джерелі змінено. D2 — там само, у
        // джерелі зник. J1 — січень 2026, новий.
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("D1", "D1", new DateTime(2025, 12, 25, 0, 0, 0, DateTimeKind.Utc), 202512, "x"),
            new CalcSubjectRowHead("D2", "D2", new DateTime(2025, 12, 26, 0, 0, 0, DateTimeKind.Utc), 202512, "x"),
        ]);
        source.Rows =
        [
            ["D1", new DateTime(2025, 12, 25, 0, 0, 0, DateTimeKind.Utc), null, 9m],
            ["J1", new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), null, 1m],
        ];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var earliest = source.Calls.Min(c => (DateTime)c.Parameters["PeriodStart"]!);
        if (!enforced)
        {
            Assert.Equal(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), earliest);
            Assert.Equal(["D1", "J1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey).Order());
            Assert.Equal(["D2"], writes.SelectMany(w => w.DeleteKeys));
            return;
        }

        Assert.Equal(new DateTime(2025, 12, 22, 0, 0, 0, DateTimeKind.Utc), earliest);
        Assert.Equal(["J1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Empty(writes.SelectMany(w => w.Conflicts));
        Assert.Equal([202601], writes.SelectMany(w => w.ChangedPeriods ?? []).Distinct());
    }

    /// <summary>
    /// ✎ project-window (етап 4c, 14-D) × integ-pi-sync-live-load: помісячна звірка (ділимий запит) рахується лише по читаних
    /// прив'язках. Інтервал архівного проєкту не читався — його «перелік ID» складався б лише з місяців сусіднього проєкту
    /// (тут — порожній запас грудня), і запобіжник «джерело порожнє» позначив би синк не звіреним із пропущеними
    /// видаленнями. Рядки архівного місяця, що зникли з джерела, не видаляються, не змінюються й розбіжністю не стають.
    /// </summary>
    /// <remarks>
    /// Мутація (локально): <c>ReconcileRead(config.Projects, …)</c> замість читаних — останній запис «не звірено», 2 пропущені
    /// видалення: тест червоний. <c>SyncChunks.Plan(intervals, config.Projects, …)</c> — місяці ріжуться в поясі архівного
    /// проєкту (перший, чий інтервал перетинає діапазон): межі шматків не на початку місяця UTC, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Помісячна_звірка_не_звіряє_інтервал_архівного_проєкту_і_не_чіпає_його_рядки()
    {
        // Архівний проєкт — в іншому поясі (+5): пояс шматків читаного діапазону від нього не залежить.
        var archived = new CalcSubjectProjectLink(1, "P25", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "Asia/Atyrau", 0, 0, 0, [])
        {
            Enforced = true,
            Archived = true,
        };
        var open = new CalcSubjectProjectLink(2, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 10, 0, [])
        {
            Enforced = true,
        };
        var (handler, store, source, _) = Create(links: [archived, open]);

        // D1, D2 — грудень 2025 (місяць архівного власника) у запасі читання 2026-го; у джерелі їх уже немає. J* — 2026-й.
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("D1", "D1", new DateTime(2025, 12, 25, 0, 0, 0, DateTimeKind.Utc), 202512, "x"),
            new CalcSubjectRowHead("D2", "D2", new DateTime(2025, 12, 26, 0, 0, 0, DateTimeKind.Utc), 202512, "x"),
            new CalcSubjectRowHead("J1", "J1", new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), 202601, "x"),
            new CalcSubjectRowHead("J2", "J2", new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), 202602, "x"),
            new CalcSubjectRowHead("J3", "J3", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
        ]);
        source.Rows =
        [
            ["J1", new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), null, 1m],
            ["J2", new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), null, 2m],
            ["J3", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), null, 3m],
        ];
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        // Читання — помісячні й лише в межах читаного проєкту (з його запасом): жодного — до 22.12.2025.
        Assert.True(source.Calls.Count > 1);
        Assert.Contains(source.Calls, c => (DateTime)c.Parameters["PeriodStart"]! == new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2025, 12, 22, 0, 0, 0, DateTimeKind.Utc), source.Calls.Min(c => (DateTime)c.Parameters["PeriodStart"]!));

        // Звірку виконано повністю: архівний інтервал у неї не входить, запобіжник не спрацював.
        Assert.True(writes[^1].Reconciled);
        Assert.Equal(0, writes[^1].SkippedDeletes);
        Assert.Equal(0, result.SkippedDeletes);
        Assert.DoesNotContain("source returned", writes[^1].Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Рядки архівного місяця: не видалено, не змінено, розбіжностей немає.
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Empty(writes.SelectMany(w => w.Conflicts));
        Assert.Equal(["J1", "J2", "J3"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey).Order());
        Assert.DoesNotContain(202512, writes.SelectMany(w => w.ChangedPeriods ?? []));
    }

    /// <summary>
    /// ✎ project-window (етап 4c, 14-D) × integ-pi-sync-live-load: те саме для НЕДІЛИМОГО запиту (перевизначення сервера) —
    /// звірка й читання йдуть по інтервалах лише читаних проєктів: інтервал архівного проєкту не читається жодного разу,
    /// його рядки не видаляються й не змінюються.
    /// </summary>
    /// <remarks>Мутація (локально): <c>ProjectIntervals(config.Projects)</c> — читання з 01.01.2025: тест червоний.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Неділимий_запит_не_читає_інтервал_архівного_проєкту_і_не_чіпає_його_рядки()
    {
        var archived = new CalcSubjectProjectLink(1, "P25", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "UTC", 0, 0, 0, [])
        {
            Enforced = true,
            Archived = true,
        };
        var open = new CalcSubjectProjectLink(2, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "UTC", 0, 10, 0, [])
        {
            Enforced = true,
        };
        var (handler, store, source, _) = Create(links: [archived, open]);
        source.Overridden = true;

        // A1 — червень 2025 (лише архівний інтервал), D1 — грудень 2025 у запасі читання 2026-го; у джерелі обох уже немає.
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("A1", "A1", new DateTime(2025, 6, 5, 0, 0, 0, DateTimeKind.Utc), 202506, "x"),
            new CalcSubjectRowHead("D1", "D1", new DateTime(2025, 12, 25, 0, 0, 0, DateTimeKind.Utc), 202512, "x"),
            new CalcSubjectRowHead("J1", "J1", new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), 202601, "x"),
            new CalcSubjectRowHead("J2", "J2", new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), 202602, "x"),
        ]);
        source.Rows =
        [
            ["J1", new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc), null, 1m],
            ["J2", new DateTime(2026, 2, 5, 0, 0, 0, DateTimeKind.Utc), null, 2m],
        ];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        // Кожне читання — цілий інтервал читаного проєкту (з запасом), і лише він.
        Assert.NotEmpty(source.Calls);
        Assert.All(source.Calls, c => Assert.Equal(
            (new DateTime(2025, 12, 22, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            ((DateTime)c.Parameters["PeriodStart"]!, (DateTime)c.Parameters["PeriodEnd"]!)));
        Assert.True(writes[^1].Reconciled);
        Assert.Equal(0, writes[^1].SkippedDeletes);
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
        Assert.Empty(writes.SelectMany(w => w.Conflicts));
        Assert.Equal(["J1", "J2"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey).Order());
    }

    /// <summary>
    /// ✎ project-window (етап 4c, §7.4): розморожування — вікно проєкту продовжено, і відкладений місяць уже не
    /// заморожений: синк читає без водяного знаку (зміну, яку знак уже пройшов, не загублено) і знімає відкладене.
    /// </summary>
    /// <remarks>Мутація (локально): рахувати «повернені» лише за погодженими — під закритим вікном тест червоний.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    public async Task Відкладена_зміна_замороженого_місяця_доходить_коли_вікно_проєкту_знову_відкрите(int windowEndsInDays, bool applied)
    {
        var link = Project2026 with { Enforced = true, WindowEndsAtUtc = Now.AddDays(windowEndsInDays) };
        var (handler, store, source, _) = Create(links: [link]);
        var mark = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var writes = Capture(store);

        // Чинний підпис діапазону — з першого (порожнього) синку: водяний знак стану з ним діє.
        await handler.SyncAsync(SubjectId, null, default);
        var signature = writes[^1].RangeSignature;
        writes.Clear();
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc), 202606, "x")]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null) { DeferredPeriods = [202606] });

        // Зміна старша за водяний знак: дельта зі знаком її не поверне.
        source.Rows = [["E1", new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc), 7m]];

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(applied ? ["E1"] : [], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(applied ? [202606] : [], writes[^1].ResolvedDeferred ?? []);
    }

    /// <summary>
    /// ✎ fx-pi-sync-heavy-month-flake: «важке» читання без годинника — тайм-аут команди адаптера (HYT00 → <see cref="Ecr.Application.Errors.SourceReadTimeoutException"/>,
    /// огляд #1149 LOW): синк вважає його тайм-аутом шматка (поділ, межа тайм-аутів), а справжній тайм-аут шматка не потрібен.
    /// </summary>
    private static Task HeavyTimeout(SyncInterval interval)
        => Task.FromException(new Ecr.Application.Errors.SourceReadTimeoutException(
            Ecr.Domain.Errors.ErrorCodes.SourceUnavailable,
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"command timeout {interval.FromUtc:yyyy-MM-dd}..{interval.ToUtc:yyyy-MM-dd}")));

    /// <summary>
    /// ✎ fx-pi-sync-heavy-month-flake: нижня межа охолодження, що не залежить від того, коли потік пулу взяв читання лютого:
    /// лютий запитано ПІСЛЯ початку січня, тайм-аут (100 мс) — не раніше за запит, охолодження (500 мс) — від тайм-ауту; отже
    /// половина стартує не раніше ніж через 600 мс від початку січня (під навантаженням — лише пізніше).
    /// </summary>
    private static void AssertCooldownSinceJanuary(List<(SyncInterval Interval, long At)> started, long halfAt)
    {
        var january = started.First(s => s.Interval.FromUtc == Utc(2026, 1, 1, 0));
        var gap = System.Diagnostics.Stopwatch.GetElapsedTime(january.At, halfAt);
        Assert.True(gap >= TimeSpan.FromMilliseconds(580), $"half started {gap.TotalMilliseconds:0} ms after January (timeout 100 + cooldown 500, 20 ms timer slack)");
    }

    /// <summary>Ends when the read has been cancelled, whenever the timer of a busy machine does it.</summary>
    private static async Task CancelledAsync(CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => cancelled.TrySetResult());
        await cancelled.Task;
    }

    private static List<CalcSubjectSyncWrite> Capture(ICalcSubjectSyncStore store)
    {
        var writes = new List<CalcSubjectSyncWrite>();
        store.When(s => s.CommitSyncAsync(Arg.Any<CalcSubjectSyncWrite>(), Arg.Any<CancellationToken>()))
            .Do(ci => writes.Add(ci.Arg<CalcSubjectSyncWrite>()));
        return writes;
    }

    /// <summary>
    /// ✎ PERF-3 (аудит calc-perf) + вимога власника: з водяним знаком звірка все одно читає ID за ВЕСЬ період проєкту (межі
    /// інтервалу проєкту, без водяного знаку), але лише колонку ID; повні рядки — лише дельтою. Зникла подія видаляється, як
    /// і раніше. До правки першим читанням був повний запит вʼюхи (<c>SELECT *</c>) — тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task З_водяним_знаком_звірка_читає_лише_ID_за_весь_період_проєкту()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = "SELECT EventId FROM View_A";
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026]), new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc), null, null,
            "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows =
        [
            ["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), 1m],
            ["E2", new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 11, 0, 0, 0, DateTimeKind.Utc), 2m],
        ];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        // ✎ integ-pi-sync-chunked: ID — помісячно, разом рівно інтервал проєкту, без водяного знаку; повні рядки — лише дельтою
        // (березень — без знаку: E2 у нас ще немає, огляд #1139 HIGH; решта місяців — із фільтром знаку).
        var interval = SyncRange.Of(Project2026);
        Assert.Equal(
            SyncChunks.Plan([interval], [Project2026], Now + SyncChunks.FutureMargin).Select(m => (m.FromUtc, m.ToUtc, CalcSubjectSyncHandler.NoWatermark)),
            source.IdCalls.Select(c => ((DateTime)c.Parameters["PeriodStart"]!, (DateTime)c.Parameters["PeriodEnd"]!, (DateTime)c.Parameters["Modified"]!)));
        Assert.Equal(11, source.RowCalls.Count(c => c.Fallback == "SELECT * FROM View_A WHERE Modified"));
        Assert.Equal(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), (DateTime)Assert.Single(source.RowCalls, c => c.Fallback == "SELECT * FROM View_A").Parameters["PeriodStart"]!);
        Assert.Equal(["E9"], writes.SelectMany(w => w.DeleteKeys));
        Assert.True(writes[^1].Reconciled);
        Assert.Equal(["E2"], writes.SelectMany(w => w.Upserts).Select(u => u.EventId)); // E1 змінено до знаку — поза дельтою
    }

    /// <summary>
    /// ✎ PERF-3: перелік ID обрізано стелею — типовий запит перечитується помісячно (шматки разом дають рівно інтервал
    /// проєкту), і звірка повна. До правки обрізаний інтервал лише пропускав видалення — тест червоний.
    /// ✎ integ-pi-sync-chunked: типовий запит тепер читає ID помісячно одразу (стеля — на місяць), без першого читання всього
    /// інтервалу.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Обрізаний_перелік_ID_перечитується_помісячно_і_звірка_повна()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = "SELECT EventId FROM View_A";
        var interval = SyncRange.Of(Project2026);
        source.TruncatedFor = (query, from, to) => query == source.IdQueryText && from == interval.FromUtc && to == interval.ToUtc;
        source.RowsFor = (from, to) => from <= new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc) && new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc) < to
            ? [["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), 1m]]
            : [];
        WithWatermark(store);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
        ]);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        var months = source.IdCalls
            .Select(c => ((DateTime)c.Parameters["PeriodStart"]!, (DateTime)c.Parameters["PeriodEnd"]!))
            .ToList();
        Assert.Equal(SyncChunks.Plan([interval], [Project2026], Now + SyncChunks.FutureMargin).Select(m => (m.FromUtc, m.ToUtc)), months);
        Assert.Equal(interval.FromUtc, months[0].Item1);
        Assert.Equal(Now + SyncChunks.FutureMargin, months[^1].Item2);
        Assert.Equal(["E9"], written!.DeleteKeys);
        Assert.True(written.Reconciled);
    }

    /// <summary>
    /// ✎ PERF-3: ⛔ обрізаний шматок — неповний перелік ID НІКОЛИ не стає видаленнями: інтервал «обрізаний», видалення
    /// пропущені й пораховані.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Обрізаний_шматок_ID_не_видаляє_нічого()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = "SELECT EventId FROM View_A";
        source.TruncatedFor = (query, from, _) => query == source.IdQueryText && from.Month <= 5;
        source.Rows = [["E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), 1m]];
        WithWatermark(store);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
        ]);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Empty(written!.DeleteKeys);
        Assert.False(written.Reconciled);
        Assert.Equal(1, written.SkippedDeletes);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (AC-1): збій читання ID місяця (звірки) — уже записані місяці лишаються, і повтор продовжує з
    /// невдалого місяця, не перечитуючи попередніх (до правки звірка всіх місяців ішла до першого запису й повтор починав з січня).
    /// ⛔ Нічого не видалено: обрізаний перелік ID і продовжений синк видалень не дають.
    /// </summary>
    /// <remarks>Мутація: звірка окремим проходом перед записом — записів немає, повтор читає січень знову.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Збій_читання_ID_місяця_лишає_записане_і_повтор_не_перечитує_записаних_місяців()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = "SELECT EventId FROM View_A";
        source.TruncatedFor = (query, _, _) => query == source.IdQueryText;
        var calls = 0;
        source.RowsFor = (_, _) => ++calls == 3 ? throw new TimeoutException("RTQP") : [];
        WithWatermark(store);
        var writes = Capture(store);

        await Assert.ThrowsAsync<TimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        var january = Assert.Single(writes);
        Assert.Empty(january.DeleteKeys);
        var signature = Sig([Project2026]);
        Assert.Equal(Utc(2026, 2, 1, 0), SyncProgress.Parse(january.RangeSignature, signature)!.DoneUntilUtc);

        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            january.RangeSignature, january.Watermark, null, null, "Failed", 0, 0, 0, 0, 0, null));
        source.Calls.Clear();
        writes.Clear();

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(Utc(2026, 2, 1, 0), (DateTime)source.Calls[0].Parameters["PeriodStart"]!);
        Assert.Equal(11, source.IdCalls.Count);
        Assert.Empty(writes.SelectMany(w => w.DeleteKeys));
    }

    /// <summary>
    /// ✎ PERF-3: перевизначений сервером запит (чи власний запит потоку) помісячно не ділиться — його умова меж невідома
    /// (події на межі шматків загубились би й були б видалені): обрізаний перелік — лише пропуск видалень, як до правки.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Перевизначений_запит_не_ділиться_помісячно()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = "SELECT EventId FROM View_A";
        source.Overridden = true;
        source.TruncatedFor = (_, _, _) => true;
        WithWatermark(store, overrideStamp: "set");
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x")]);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => handler.SyncAsync(SubjectId, null, default));

        // Один запит ID (без помісячних), далі дельта — обрізана, синк невдалий, нічого не записано.
        Assert.Equal(["SELECT EventId FROM View_A", "SELECT * FROM View_A WHERE Modified"], source.Calls.Select(c => c.Fallback));
        Assert.Null(written);
    }

    private static void WithWatermark(ICalcSubjectSyncStore store, string? overrideStamp = null)
        => store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026], overrideStamp: overrideStamp), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, null,
            "Succeeded", 0, 0, 0, 0, 0, null));

    private static (CalcSubjectSyncHandler Handler, ICalcSubjectSyncStore Store, FakeView Source, IBackgroundJobScheduler Jobs) Create(
        IReadOnlyList<CalcSubjectProjectLink>? links = null, CalcSubjectInfo? subject = null, CalcSubjectSyncOptions? options = null,
        Func<DateTime>? now = null, IReadOnlyList<CalcSubjectRuleInfo>? rules = null)
    {
        var store = Substitute.For<ICalcSubjectSyncStore>();
        store.FindStreamAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => new CalcSubjectStreamConfig((subject ?? Subject) with { Id = ci.ArgAt<int>(0) }, "View_A", Stream, [], links ?? [Project2026]));
        store.ListRowHeadsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ApprovedPeriodsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new HashSet<int>());

        // Як сховище: брудні періоди накопичуються в стані між записами й знімаються після постановки прогону.
        var dirty = new SortedSet<int>();
        store.CommitSyncAsync(Arg.Any<CalcSubjectSyncWrite>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (ci.Arg<CalcSubjectSyncWrite>() is not { } w)
                {
                    return new CalcSubjectSyncCommit([], 0, []);
                }

                dirty.UnionWith(w.ChangedPeriods ?? []);
                return new CalcSubjectSyncCommit([.. dirty], w.Conflicts.Count, []);
            });
        store.When(s => s.ClearDirtyPeriodsAsync(Arg.Any<int>(), Arg.Any<IReadOnlyList<int>>(), Arg.Any<CancellationToken>()))
            .Do(ci => dirty.ExceptWith(ci.ArgAt<IReadOnlyList<int>>(1)));
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(_ => now?.Invoke() ?? Now);
        var source = new FakeView { IdQueryText = IdText };
        var handler = new CalcSubjectSyncHandler(
            store, [source], [source], jobs, clock, RulesOf(rules), null, options ?? new CalcSubjectSyncOptions(TimeSpan.FromSeconds(30), TimeSpan.Zero),
            new CalcSubjectSyncGate(), null, new SyncProbeMemory());
        return (handler, store, source, jobs);
    }

    /// <summary>
    /// Вʼюха-підробка: колонки EventId, StartTime, Modified, Value (типово); кожен виклик записано; як джерело — віддає лише рядки,
    /// чий StartTime у межах запиту [@PeriodStart; @PeriodEnd).
    /// </summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        private readonly Lock gate = new();
        private int concurrent;

        public IReadOnlyList<string> Columns { get; set; } = ["EventId", "StartTime", "Modified", "Value"];

        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public Func<DateTime, DateTime, IReadOnlyList<object?[]>>? RowsFor { get; set; }

        /// <summary>✎ integ-pi-sync-live-load: рядки за текстом запиту (гілки UNION ALL — кожна свої).</summary>
        public Func<string?, IReadOnlyList<object?[]>>? RowsByQuery { get; set; }

        public Func<string?, SyncInterval, CancellationToken, Task>? BeforeRead { get; set; }

        public Exception? Failure { get; set; }

        public int MaxConcurrent { get; private set; }

        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> Calls { get; } = [];

        /// <summary>Читання ID-звірки (запит лише ID).</summary>
        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> IdCalls
            => [.. Calls.Where(c => IdQueryText is not null && c.Fallback == IdQueryText)];

        /// <summary>Читання повних рядків (дельта).</summary>
        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> RowCalls
            => [.. Calls.Where(c => IdQueryText is null || c.Fallback != IdQueryText)];

        /// <summary>Межі читання повних рядків.</summary>
        public SyncInterval RowInterval(Index call)
            => new((DateTime)RowCalls[call].Parameters["PeriodStart"]!, (DateTime)RowCalls[call].Parameters["PeriodEnd"]!);

        public IReadOnlyDictionary<string, object?>? LastParameters => Calls.Count == 0 ? null : Calls[^1].Parameters;

        public ExternalTransport Transport { get; set; } = ExternalTransport.PiSqlClient;

        public TimeZoneInfo? DriverZone { get; set; }

        public TimeZoneInfo? LegacyDriverZone { get; set; }

        public string DefaultRangeColumn => "StartTime";

        public SyncInterval Interval(Index call)
            => new((DateTime)Calls[call].Parameters["PeriodStart"]!, (DateTime)Calls[call].Parameters["PeriodEnd"]!);

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public async Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            var from = (DateTime)parameters["PeriodStart"]!;
            var to = (DateTime)parameters["PeriodEnd"]!;
            lock (gate)
            {
                Calls.Add((queryKey, fallbackQuery, parameters));
                MaxConcurrent = Math.Max(MaxConcurrent, ++concurrent);
            }

            try
            {
                if (BeforeRead is not null)
                {
                    await BeforeRead(fallbackQuery, new SyncInterval(from, to), ct);
                }

                if (Failure is not null)
                {
                    throw Failure;
                }

                var rows = RowsFor?.Invoke(from, to) ?? RowsByQuery?.Invoke(fallbackQuery) ?? Rows;
                var range = Columns.ToList().FindIndex(c => string.Equals(c, "StartTime", StringComparison.OrdinalIgnoreCase));
                if (range >= 0)
                {
                    rows = [.. rows.Where(r => r[range] is not DateTime t || (t.Ticks >= from.Ticks && t.Ticks < to.Ticks))];
                }

                // Як джерело: з водяним знаком повертаються лише рядки, змінені після нього (без колонки Modified — усі).
                var modified = Columns.ToList().FindIndex(c => string.Equals(c, "Modified", StringComparison.OrdinalIgnoreCase));
                if (modified >= 0 && parameters.TryGetValue("Modified", out var mark) && mark is DateTime m && m > CalcSubjectSyncHandler.NoWatermark)
                {
                    rows = [.. rows.Where(r => r[modified] is DateTime t && t > m)];
                }

                var truncated = TruncatedFor?.Invoke(fallbackQuery, from, to) ?? false;
                if (fallbackQuery is not null && fallbackQuery.StartsWith(TablePrefix, StringComparison.Ordinal))
                {
                    // ✎ integ-pi-read-architecture: одне читання таблиці — усі колонки підробки (надмножина потрібних).
                    return new ExternalTable([.. Columns], [.. rows], truncated);
                }

                if (fallbackQuery is not null && fallbackQuery.StartsWith(ProbePrefix, StringComparison.Ordinal))
                {
                    // ✎ integ-pi-read-architecture: проба — лише «ID, час зміни» тих самих рядків.
                    var pid = Columns.ToList().FindIndex(c => string.Equals(c, "EventId", StringComparison.OrdinalIgnoreCase));
                    var pmod = Columns.ToList().FindIndex(c => string.Equals(c, "Modified", StringComparison.OrdinalIgnoreCase));
                    return new ExternalTable(["ID", "Modified"], [.. rows.Select(r => (IReadOnlyList<object?>)[r[pid], r[pmod]])], truncated);
                }

                if (IdQueryText is not null && string.Equals(fallbackQuery, IdQueryText, StringComparison.Ordinal))
                {
                    // ✎ PERF-3: проєкція — лише колонка ID (як SELECT [id] у PI).
                    var id = Columns.ToList().FindIndex(c => string.Equals(c, "EventId", StringComparison.OrdinalIgnoreCase));
                    return new ExternalTable(["EventId"], [.. rows.Select(r => (IReadOnlyList<object?>)[r[id]])], truncated);
                }

                return new ExternalTable([.. Columns], [.. rows], truncated);
            }
            finally
            {
                lock (gate)
                {
                    concurrent--;
                }
            }
        }

        public string ViewQuery(string view, string rangeColumn, string? modifiedColumn)
            => "SELECT * FROM " + view + (modifiedColumn is null ? string.Empty : " WHERE " + modifiedColumn);

        /// <summary>✎ PERF-3: текст запиту лише ID; <c>null</c> — адаптер проєкції не вміє (типово, як до правки).</summary>
        public string? IdQueryText { get; set; }

        /// <summary>✎ PERF-3: які читання повертаються «обрізаними стелею» (запит, від, до).</summary>
        public Func<string?, DateTime, DateTime, bool>? TruncatedFor { get; set; }

        /// <summary>✎ PERF-3: запит перевизначено ключем налаштувань сервера.</summary>
        public bool Overridden { get; set; }

        public string? IdQuery(string view, string rangeColumn, string idColumn) => IdQueryText;

        /// <summary>✎ integ-pi-read-architecture: префікс тексту проби змін підробки.</summary>
        public const string ProbePrefix = "PROBE ";

        /// <summary>✎ integ-pi-read-architecture: адаптер уміє пробу змін (типово — ні, як до правки).</summary>
        public bool ProbeEnabled { get; set; }

        public string? ProbeQuery(string from, string rangeColumn, string idColumn, string modifiedColumn)
            => ProbeEnabled ? $"{ProbePrefix}{from}|{idColumn}|{modifiedColumn}" : null;

        /// <summary>✎ integ-pi-read-architecture: префікс тексту читання таблиці підробки.</summary>
        public const string TablePrefix = "TABLE ";

        /// <summary>✎ integ-pi-read-architecture: адаптер уміє одне читання таблиці для локальних гілок (типово — ні).</summary>
        public bool TableEnabled { get; set; }

        public string? TableQuery(string from, string rangeColumn, IReadOnlyList<string> columns)
            => TableEnabled ? $"{TablePrefix}{from}|{string.Join(',', columns)}" : null;

        /// <summary>Читання проби змін.</summary>
        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> ProbeCalls
            => [.. Calls.Where(c => c.Fallback is not null && c.Fallback.StartsWith(ProbePrefix, StringComparison.Ordinal))];

        /// <summary>Повні читання (не проба).</summary>
        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> FullCalls
            => [.. Calls.Where(c => c.Fallback is null || !c.Fallback.StartsWith(ProbePrefix, StringComparison.Ordinal))];

        public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(Overridden);
    }
}
