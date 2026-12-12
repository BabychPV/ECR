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
public sealed class CalcSubjectSyncHandlerTests
{
    private const int SubjectId = 5;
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        var result = await handler.SyncAsync(SubjectId, 7, default);

        Assert.NotNull(written);
        Assert.Equal(["E1", "E3"], written!.Upserts.Select(u => u.RowKey)); // E2 — погоджений лютий: лише проблема
        Assert.Equal("E2", Assert.Single(written.Conflicts).RowKey);
        Assert.Equal(new DateTime(2026, 3, 7, 0, 0, 0, DateTimeKind.Utc), written.Watermark);
        Assert.Equal(SyncRange.Signature(SyncRange.Union([Project2026])), written.RangeSignature);
        Assert.Equal([202603, 202604], result.EnqueuedPeriods);
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202603), Arg.Any<CalcSubjectRunRequest>(), Arg.Any<CancellationToken>(), 7);
        await jobs.DidNotReceive().EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            CalcSubjectService.TargetKey(SubjectId, 202602), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        Assert.Equal(new SyncInterval(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            new SyncInterval((DateTime)source.LastParameters!["PeriodStart"]!, (DateTime)source.LastParameters["PeriodEnd"]!));
        // Першого синку — без водяного знаку: дельта бере повне читання ID-звірки того ж інтервалу (один запит, не два).
        Assert.Equal(CalcSubjectSyncHandler.NoWatermark, source.LastParameters["Modified"]);
        Assert.Single(source.Calls);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Водяний_знак_діє_лише_доки_діапазон_той_самий()
    {
        var (handler, store, source, _) = Create();
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var signature = SyncRange.Signature(SyncRange.Union([Project2026]));
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(mark, source.LastParameters!["Modified"]);

        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo("other-range", mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(CalcSubjectSyncHandler.NoWatermark, source.LastParameters!["Modified"]);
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        var result = await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E9"], written!.DeleteKeys);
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
        Assert.Equal(string.Empty, written.RangeSignature);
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
        source.RowsFor = (from, to) => from.Year == 2025 && to.Year == 2026
            ? []
            : [.. y2026.Select(id => new object?[] { id, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), null, 1m })];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
            [.. y2025.Select(id => new CalcSubjectRowHead(id, id, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), 202506, "x")),
             .. y2026.Select(id => new CalcSubjectRowHead(id, id, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), 202606, "x"))]);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Empty(written!.DeleteKeys);
        Assert.Equal(900, written.SkippedDeletes);
        Assert.False(written.Reconciled);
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(202601, written!.Upserts.Single(u => u.RowKey == "E1").PeriodKey);
        Assert.Equal(202602, written.Upserts.Single(u => u.RowKey == "E2").PeriodKey); // бачать обидва — пояс меншого Id

        // ✎ огляд #1112 №4: місцевий день рядка (за ним — вікно дозволу) — той самий пояс, що й період.
        Assert.Equal(new DateTime(2026, 1, 31), written.Upserts.Single(u => u.RowKey == "E1").LocalDate);
        Assert.Equal(new DateTime(2026, 2, 1), written.Upserts.Single(u => u.RowKey == "E2").LocalDate);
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        var row = written!.Upserts.Single(u => u.RowKey == "E1");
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

    /// <summary>Пояс клієнта драйвера: +2 (листопад на клієнті FLE).</summary>
    private static readonly TimeZoneInfo Client = TimeZoneInfo.CreateCustomTimeZone("Test +2", TimeSpan.FromHours(2), "Test +2", "Test +2");

    /// <summary>
    /// ✎ pi-sql-local-time (огляд #1126 HIGH): рядки погодженого періоду, записані до переведення часу драйвера, мають хеш сирого
    /// часу клієнта з позначкою UTC (до #1123) або його «місцевої» форми (#1123). Те саме джерело після переведення — без змін,
    /// а не «змінено після погодження» на кожному рядку.
    /// </summary>
    /// <remarks>Мутація: SyncPlan без колишніх форм — два конфлікти.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядки_погодженого_періоду_в_старих_формах_часу_не_є_змінами()
    {
        var site = new CalcSubjectProjectLink(1, "P26", new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), "Asia/Atyrau", 0, 0, 0, []);
        var (handler, store, source, _) = Create(links: [site]);
        source.DriverZone = Client;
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal("E3", Assert.Single(written!.Conflicts).RowKey);
        Assert.Empty(written.Upserts);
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
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var old = SyncRange.Signature(SyncRange.Union([Project2026]));
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(old, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(CalcSubjectSyncHandler.NoWatermark, source.LastParameters!["Modified"]);
        Assert.Equal(old + CalcSubjectSyncHandler.UtcWatermarkMark, written!.RangeSignature);

        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(written.RangeSignature, mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        await handler.SyncAsync(SubjectId, null, default);
        Assert.Equal(mark, source.LastParameters!["Modified"]);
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        var row = written!.Upserts.Single(u => u.RowKey == "E1");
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        var row = written!.Upserts.Single(u => u.RowKey == "E1");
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
        const string query = "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Auto_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
                             + " UNION ALL SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Manual_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = query });
        source.Columns = ["Value", "StartTime", "Modified", "EventId"]; // ID — не перша колонка
        source.Rows =
        [
            [1m, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), null, "E1"],
            [2m, new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), null, "E5"], // з ручної вʼюхи
        ];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E5", "E5", new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x"),
        ]);
        var mark = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            SyncRange.Signature(SyncRange.Union([Project2026])), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E9"], written!.DeleteKeys);   // E1/E5 не змінені після знаку (дельта порожня) — лишаються за звіркою ID
        Assert.Empty(written.Upserts);
        Assert.All(source.Calls, c => Assert.Equal((RunCalcSubjectHandler.QueryKeyPrefix + "STREAM_A", query), (c.QueryKey, c.Fallback)));
        Assert.Equal(2, source.Calls.Count);
        Assert.Equal(CalcSubjectSyncHandler.NoWatermark, source.Calls[0].Parameters["Modified"]); // звірка — без водяного знаку
        Assert.Equal(mark, source.Calls[1].Parameters["Modified"]); // дельта — з водяним знаком
    }

    /// <summary>✎ fx-calc-streams-live-ready (AC-2): результат запиту без колонки ID потоку — синк невдалий, нічого не видалено.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-AC-2")]
    public async Task Без_колонки_ID_потоку_в_запиті_синк_невдалий_і_нічого_не_видаляє()
    {
        var (handler, store, source, _) = Create();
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
            SyncRange.Signature(SyncRange.Union([Project2026])), Now, null, null, "Succeeded", 0, 0, 0, 0, 0, null));

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["SELECT * FROM View_A", "SELECT * FROM View_A WHERE Modified"], source.Calls.Select(c => c.Fallback));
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
            SyncRange.Signature(SyncRange.Union([Project2026])), new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc), null, null,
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
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await handler.SyncAsync(SubjectId, null, default);

        var interval = SyncRange.Of(Project2026);
        Assert.Equal(["SELECT EventId FROM View_A", "SELECT * FROM View_A WHERE Modified"], source.Calls.Select(c => c.Fallback));
        var ids = source.Calls[0].Parameters;
        Assert.Equal((interval.FromUtc, interval.ToUtc, CalcSubjectSyncHandler.NoWatermark), ((DateTime)ids["PeriodStart"]!, (DateTime)ids["PeriodEnd"]!, (DateTime)ids["Modified"]!));
        Assert.Equal(["E9"], written!.DeleteKeys);
        Assert.True(written.Reconciled);
        Assert.Equal(["E2"], written.Upserts.Select(u => u.EventId));
    }

    /// <summary>
    /// ✎ PERF-3: перелік ID обрізано стелею — типовий запит перечитується помісячно (шматки разом дають рівно інтервал
    /// проєкту), і звірка повна. До правки обрізаний інтервал лише пропускав видалення — тест червоний.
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

        var months = source.Calls.Skip(1).Where(c => c.Fallback == source.IdQueryText)
            .Select(c => ((DateTime)c.Parameters["PeriodStart"]!, (DateTime)c.Parameters["PeriodEnd"]!))
            .ToList();
        Assert.Equal(SyncRange.Months(interval).Select(m => (m.FromUtc, m.ToUtc)), months);
        Assert.Equal(interval.FromUtc, months[0].Item1);
        Assert.Equal(interval.ToUtc, months[^1].Item2);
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

    /// <summary>✎ PERF-3: ⛔ збій читання шматка ID — синк невдалий, нічого не записано (і не видалено).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Збій_читання_шматка_ID_нічого_не_записує()
    {
        var (handler, store, source, _) = Create();
        source.IdQueryText = "SELECT EventId FROM View_A";
        source.TruncatedFor = (query, _, _) => query == source.IdQueryText;
        var calls = 0;
        source.RowsFor = (_, _) => ++calls == 3 ? throw new TimeoutException("RTQP") : [];
        WithWatermark(store);

        await Assert.ThrowsAsync<TimeoutException>(() => handler.SyncAsync(SubjectId, null, default));

        await store.DidNotReceiveWithAnyArgs().CommitSyncAsync(default!, default);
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
        WithWatermark(store);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectRowHead("E9", "E9", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), 202605, "x")]);
        CalcSubjectSyncWrite? written = null;
        await store.CommitSyncAsync(Arg.Do<CalcSubjectSyncWrite>(w => written = w), Arg.Any<CancellationToken>());

        await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => handler.SyncAsync(SubjectId, null, default));

        // Один запит ID (без помісячних), далі дельта — обрізана, синк невдалий, нічого не записано.
        Assert.Equal(["SELECT EventId FROM View_A", "SELECT * FROM View_A WHERE Modified"], source.Calls.Select(c => c.Fallback));
        Assert.Null(written);
    }

    private static void WithWatermark(ICalcSubjectSyncStore store)
        => store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            SyncRange.Signature(SyncRange.Union([Project2026])), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), null, null,
            "Succeeded", 0, 0, 0, 0, 0, null));

    private static (CalcSubjectSyncHandler Handler, ICalcSubjectSyncStore Store, FakeView Source, IBackgroundJobScheduler Jobs) Create(
        IReadOnlyList<CalcSubjectProjectLink>? links = null, CalcSubjectInfo? subject = null)
    {
        var store = Substitute.For<ICalcSubjectSyncStore>();
        store.FindStreamAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectStreamConfig(subject ?? Subject, "View_A", Stream, [], links ?? [Project2026]));
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns([]);
        store.ApprovedPeriodsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new HashSet<int>());
        store.CommitSyncAsync(Arg.Any<CalcSubjectSyncWrite>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<CalcSubjectSyncWrite>() is { } w
                ? new CalcSubjectSyncCommit(w.ChangedPeriods ?? [], w.Conflicts.Count, [])
                : new CalcSubjectSyncCommit([], 0, []));
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        var source = new FakeView();
        return (new CalcSubjectSyncHandler(store, [source], [source], jobs, clock), store, source, jobs);
    }

    /// <summary>Вʼюха-підробка: колонки EventId, StartTime, Modified, Value (типово); кожен виклик записано.</summary>
    private sealed class FakeView : IExternalTableSource, IExternalEventIdSource
    {
        public IReadOnlyList<string> Columns { get; set; } = ["EventId", "StartTime", "Modified", "Value"];

        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public Func<DateTime, DateTime, IReadOnlyList<object?[]>>? RowsFor { get; set; }

        public Exception? Failure { get; set; }

        public List<(string QueryKey, string? Fallback, IReadOnlyDictionary<string, object?> Parameters)> Calls { get; } = [];

        public IReadOnlyDictionary<string, object?>? LastParameters => Calls.Count == 0 ? null : Calls[^1].Parameters;

        public ExternalTransport Transport { get; set; } = ExternalTransport.PiSqlClient;

        public TimeZoneInfo? DriverZone { get; set; }

        public string DefaultRangeColumn => "StartTime";

        public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, IReadOnlyDictionary<string, object?> parameters, int maxRows,
            CancellationToken ct)
        {
            Calls.Add((queryKey, fallbackQuery, parameters));
            if (Failure is not null)
            {
                throw Failure;
            }

            var rows = RowsFor?.Invoke((DateTime)parameters["PeriodStart"]!, (DateTime)parameters["PeriodEnd"]!) ?? Rows;

            // Як джерело: з водяним знаком повертаються лише рядки, змінені після нього (без колонки Modified — усі).
            var modified = Columns.ToList().FindIndex(c => string.Equals(c, "Modified", StringComparison.OrdinalIgnoreCase));
            if (modified >= 0 && parameters.TryGetValue("Modified", out var mark) && mark is DateTime m && m > CalcSubjectSyncHandler.NoWatermark)
            {
                rows = [.. rows.Where(r => r[modified] is DateTime t && t > m)];
            }

            var from = (DateTime)parameters["PeriodStart"]!;
            var to = (DateTime)parameters["PeriodEnd"]!;
            var truncated = TruncatedFor?.Invoke(fallbackQuery, from, to) ?? false;
            if (IdQueryText is not null && string.Equals(fallbackQuery, IdQueryText, StringComparison.Ordinal))
            {
                // ✎ PERF-3: проєкція — лише колонка ID (як SELECT [id] у PI).
                var id = Columns.ToList().FindIndex(c => string.Equals(c, "EventId", StringComparison.OrdinalIgnoreCase));
                return Task.FromResult(new ExternalTable(["EventId"], [.. rows.Select(r => (IReadOnlyList<object?>)[r[id]])], truncated));
            }

            return Task.FromResult(new ExternalTable([.. Columns], [.. rows], truncated));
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

        public Task<bool> HasQueryOverrideAsync(int dataSourceId, string queryKey, CancellationToken ct) => Task.FromResult(Overridden);
    }
}
