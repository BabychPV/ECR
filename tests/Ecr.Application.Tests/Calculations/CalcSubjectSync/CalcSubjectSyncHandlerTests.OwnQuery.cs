using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query (план «вікно проєкту» §4): синк потоку з ВЛАСНИМ запитом на довгому вікні — два-три прив'язані роки
/// з хвостом 180 днів. Ділимий власний запит читається помісячно (стеля рядків — на місяць); неділимий — по інтервалу кожного
/// проєкту; зміна конфігурації скидає водяний знак; дублікати ключів і стеля неділимого запиту — у стані синку.
/// </summary>
public sealed partial class CalcSubjectSyncHandlerTests
{
    /// <summary>Ділимий власний запит форми робочих потоків: пара меж на колонці діапазону в кожній гілці, без <c>@Modified</c>.</summary>
    private const string SplitQuery =
        "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Auto_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd"
        + " UNION ALL SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Manual_V WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd";

    /// <summary>Неділимий власний запит: верхня межа — на іншій колонці; фільтрує за <c>@Modified</c>.</summary>
    private const string WholeQuery =
        "SELECT ID AS EventId, StartTime, Modified, V AS Value FROM Auto_V WHERE StartTime >= @PeriodStart AND EndTime < @PeriodEnd AND Modified >= @Modified";

    private static readonly TimeSpan LongestMonth = TimeSpan.FromDays(31);

    /// <summary>
    /// ✎ злиття integ-pi-sync-live-load: гілки <see cref="SplitQuery"/> — синк читає їх ПО ОДНІЙ (кожна — окремий виклик джерела).
    /// </summary>
    private static readonly string[] SplitBranches = SplitQuery.Split(" UNION ALL ");

    /// <summary>Рядки джерела — лише з першої гілки (друга порожня): інакше підробка віддала б ті самі рядки обом гілкам.</summary>
    private static void FirstBranchRows(FakeView source, IReadOnlyList<object?[]> rows)
        => source.RowsByQuery = q => q == SplitBranches[1] ? [] : rows;

    /// <summary>Проєкт року з хвостом 180 днів після кінця: інтервал <c>[01.01; 30.06 наступного року)</c>.</summary>
    private static CalcSubjectProjectLink Year(int id, int year)
        => new(id, "P" + year, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), "UTC", 0, 0, 180, []);

    private static object?[] Row(string id, DateTime start, DateTime? modified = null, decimal value = 1m) => [id, start, modified, value];

    /// <summary>
    /// Два прив'язані роки з хвостом 180 днів, ділимий власний запит без <c>@Modified</c>: жодне читання не довше місяця; місяць,
    /// спільний для інтервалів обох проєктів, читається один раз; читання звірки служить і дельтою (другий запит — лише для
    /// шматка, обрізаного до «зараз + доба»); рядок із перекриття хвостів записано один раз.
    /// </summary>
    /// <remarks>
    /// Мутації (докази): власний запит неділимий (як до правки) — читання по 546 днів, червоніє межа місяця; без спільного місяця —
    /// 37 читань; без повторного використання читання звірки — 55.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    public async Task Два_роки_з_хвостом_180_днів_власний_запит_читається_помісячно_без_повторів()
    {
        IReadOnlyList<CalcSubjectProjectLink> links = [Year(1, 2025), Year(2, 2026)];
        var subject = Subject with { SourceQuery = SplitQuery };
        var (handler, store, source, _) = Create(links: links, subject: subject);
        FirstBranchRows(source,
        [
            Row("A", Utc(2025, 3, 1, 0)),
            Row("B", Utc(2026, 3, 1, 0)), // у перекритті: хвіст 2025-го і рік 2026
            Row("C", Utc(2026, 9, 1, 0)),
        ]);
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        // ✎ злиття integ-pi-sync-live-load: гілки UNION ALL — по одній; ОДИН прохід по місяцях обʼєднання до «зараз + доба» —
        // читання місяця служить і звірці, і дельті; місяці після «зараз + доба» не читаються.
        Assert.All(source.Calls, c => Assert.Contains(c.Fallback, SplitBranches));
        var spans = source.Calls.Select((_, i) => source.Interval(i)).ToList();
        Assert.All(spans, s => Assert.True(s.ToUtc - s.FromUtc <= LongestMonth, $"{s.FromUtc:yyyy-MM-dd}..{s.ToUtc:yyyy-MM-dd}"));
        Assert.Equal(spans.Count, source.Calls.Select((c, i) => (c.Fallback, spans[i])).Distinct().Count());

        // 24 місяці обʼєднання (січень 2025 — обрізаний грудень 2026) × 2 гілки, кожен місяць — один раз.
        Assert.Equal(48, source.Calls.Count);
        Assert.Equal(24, spans.Distinct().Count());
        Assert.Equal(new SyncInterval(Utc(2026, 12, 1, 0), Now + SyncChunks.FutureMargin), spans[^1]);
        Assert.Equal(Utc(2025, 1, 1, 0), spans.Min(s => s.FromUtc));
        Assert.Equal(Now + SyncChunks.FutureMargin, spans.Max(s => s.ToUtc));

        Assert.Equal(["A", "B", "C"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(3, result.RowsRead);
        Assert.True(writes[^1].Reconciled);
        Assert.Equal(Sig(links, subject), writes[^1].RangeSignature);
    }

    /// <summary>
    /// Три прив'язані роки з хвостом 180 днів: помісячно, зникла подія видаляється, подія з перекриття не вважається зниклою жодним
    /// із двох інтервалів, що її містять.
    /// </summary>
    /// <remarks>Мутація: власний запит неділимий — читання по 546 днів, червоніє межа місяця.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    public async Task Три_роки_з_хвостом_180_днів_звірка_і_дельта_помісячно()
    {
        IReadOnlyList<CalcSubjectProjectLink> links = [Year(1, 2024), Year(2, 2025), Year(3, 2026)];
        var subject = Subject with { SourceQuery = SplitQuery };
        var (handler, store, source, _) = Create(links: links, subject: subject);
        FirstBranchRows(source,
        [
            Row("A", Utc(2024, 2, 1, 0)),
            Row("B", Utc(2025, 2, 1, 0)), // хвіст 2024-го і рік 2025
            Row("C", Utc(2026, 2, 1, 0)), // хвіст 2025-го і рік 2026
        ]);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("B", "B", Utc(2025, 2, 1, 0), 202502, "x"),
            new CalcSubjectRowHead("GONE", "GONE", Utc(2025, 3, 1, 0), 202503, "x"),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var spans = source.Calls.Select((_, i) => source.Interval(i)).ToList();
        Assert.All(spans, s => Assert.True(s.ToUtc - s.FromUtc <= LongestMonth, $"{s.FromUtc:yyyy-MM-dd}..{s.ToUtc:yyyy-MM-dd}"));
        Assert.Equal(spans.Count, source.Calls.Select((c, i) => (c.Fallback, spans[i])).Distinct().Count());
        Assert.Equal(Utc(2024, 1, 1, 0), spans.Min(s => s.FromUtc));
        Assert.Equal(Now + SyncChunks.FutureMargin, spans.Max(s => s.ToUtc)); // ✎ злиття integ-pi-sync-live-load: до «зараз + доба»
        Assert.Equal(["A", "B", "C"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(["GONE"], writes.SelectMany(w => w.DeleteKeys));
        Assert.Equal(0, writes.Sum(w => w.SkippedDeletes));
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// Інтервал проєкту понад стелю рядків, а кожен місяць — під нею: ділимий власний запит читається помісячно, звірка повна й
    /// видалення ЗАСТОСОВУЮТЬСЯ. До правки власний запит читався цілим інтервалом: перелік ID обрізаний, дельта понад стелю —
    /// синк невдалий.
    /// </summary>
    /// <remarks>Мутація: власний запит неділимий — виняток «понад стелю» замість запису.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-1")]
    public async Task Інтервал_понад_стелю_з_ділимим_власним_запитом_видалення_застосовуються()
    {
        var subject = Subject with { SourceQuery = SplitQuery };
        var (handler, store, source, _) = Create(subject: subject);
        source.TruncatedFor = (_, from, to) => to - from > LongestMonth; // довше за місяць — понад стелю
        source.Rows = [Row("E1", Utc(2026, 3, 1, 0))];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", Utc(2026, 3, 1, 0), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", Utc(2026, 5, 1, 0), 202605, "x"),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["E9"], writes.SelectMany(w => w.DeleteKeys));
        Assert.Equal(0, writes.Sum(w => w.SkippedDeletes));
        Assert.True(writes[^1].Reconciled);
        Assert.DoesNotContain("warning", writes[^1].Message ?? string.Empty, StringComparison.Ordinal);
        await store.DidNotReceiveWithAnyArgs().RecordSyncFailureAsync(default, default!, default, default);
    }

    /// <summary>
    /// Неділимий власний запит понад стелю: як і раніше, цілим інтервалом проєкту, видалення ПРОПУЩЕНО — і тепер у стані синку
    /// явне попередження з причиною, чому запит не читається помісячно.
    /// </summary>
    /// <remarks>Мутація: без попередження в повідомленні — червоніє перевірка тексту стану.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-6")]
    public async Task Неділимий_запит_понад_стелю_видалення_пропущено_і_є_попередження()
    {
        var subject = Subject with { SourceQuery = WholeQuery };
        var (handler, store, source, _) = Create(subject: subject);
        var mark = Utc(2026, 1, 1, 0);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(Sig([Project2026], subject), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows = [Row("E1", Utc(2026, 3, 1, 0))];
        // Читання звірки (без знаку) — понад стелю; дельта зі знаком — мала.
        source.TruncatedFor = (_, _, _) => Equals(source.LastParameters!["Modified"], CalcSubjectSyncHandler.NoWatermark);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", Utc(2026, 3, 1, 0), 202603, "x"),
            new CalcSubjectRowHead("E9", "E9", Utc(2026, 5, 1, 0), 202605, "x"),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal([SyncRange.Of(Project2026), SyncRange.Of(Project2026)], source.Calls.Select((_, i) => source.Interval(i)));
        var written = Assert.Single(writes);
        Assert.Empty(written.DeleteKeys);
        Assert.Equal(1, written.SkippedDeletes);
        Assert.False(written.Reconciled);
        var reason = StreamQueryMode.UnsafeReason;
        Assert.Contains(CalcSubjectSyncHandler.CapWarning(reason), written.Message, StringComparison.Ordinal);
        Assert.Contains("deletions are skipped", written.Message, StringComparison.Ordinal);
        Assert.Contains(SyncPlan.SourceTruncatedReason, written.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Неділимий запит, дельта теж понад стелю (без водяного знаку): синк невдалий, як і раніше, а текст відмови (його показує
    /// стан потоку) називає причину — запит читається цілими інтервалами, а не помісячно.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-6")]
    public async Task Неділимий_запит_з_дельтою_понад_стелю_невдалий_і_причину_названо()
    {
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = WholeQuery });
        source.TruncatedFor = (_, _, _) => true;
        string? recorded = null;
        await store.RecordSyncFailureAsync(SubjectId, Arg.Do<string>(m => recorded = m), Now, Arg.Any<CancellationToken>());

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal(CalcSubjectSyncHandler.DeltaTruncatedKey, error.Details!["messageKey"]);
        Assert.Contains("не помісячно (" + StreamQueryMode.UnsafeReason, recorded, StringComparison.Ordinal);
        await store.DidNotReceiveWithAnyArgs().CommitSyncAsync(default!, default);
    }

    /// <summary>
    /// Неділимий запит на двох роках із хвостом: змінені рядки читаються по інтервалу КОЖНОГО проєкту (а не одним читанням
    /// злитого діапазону), читання звірки служить дельтою, рядок із перекриття хвостів записано один раз.
    /// </summary>
    /// <remarks>
    /// Мутації (докази): дельта по злитому діапазону — третє читання <c>[2025-01-01; 2027-06-30)</c>; без відсіву перекриття — «B»
    /// записано двічі.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-2")]
    public async Task Неділимий_запит_читає_зміни_по_інтервалу_кожного_проєкту_а_перекриття_бере_один_раз()
    {
        IReadOnlyList<CalcSubjectProjectLink> links = [Year(1, 2025), Year(2, 2026)];
        var (handler, store, source, _) = Create(links: links, subject: Subject with { SourceQuery = WholeQuery });
        source.Rows =
        [
            Row("A", Utc(2025, 3, 1, 0)),
            Row("B", Utc(2026, 3, 1, 0)), // у перекритті — його повертають читання обох інтервалів
            Row("C", Utc(2026, 9, 1, 0)),
        ];
        var writes = Capture(store);

        var result = await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal([SyncRange.Of(links[0]), SyncRange.Of(links[1])], source.Calls.Select((_, i) => source.Interval(i)));
        Assert.Equal(["A", "B", "C"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(3, result.RowsRead);
        Assert.Equal(2, writes.Count); // кожен інтервал — свій запис
        Assert.True(writes[^1].Reconciled);
    }

    /// <summary>
    /// Перекриття хвостів: той самий ключ у читаннях двох інтервалів у РІЗНИХ версіях — лишається пізніша за часом зміни, хоч би
    /// в якому з читань вона прийшла.
    /// </summary>
    /// <remarks>Мутація: «останнє читання перемагає» — записано старішу версію (значення 1).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-2")]
    public async Task У_перекритті_інтервалів_перемагає_рядок_з_пізнішим_часом_зміни()
    {
        IReadOnlyList<CalcSubjectProjectLink> links = [Year(1, 2025), Year(2, 2026)];
        var (handler, store, source, _) = Create(links: links, subject: Subject with { SourceQuery = WholeQuery });
        // Перше читання (інтервал 2025) бачить новішу версію, друге (2026) — старішу.
        source.RowsFor = (from, _) => from.Year == 2025
            ? [Row("B", Utc(2026, 3, 1, 0), Utc(2026, 3, 10, 0), 2m)]
            : [Row("B", Utc(2026, 3, 1, 0), Utc(2026, 3, 5, 0), 1m)];
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var written = Assert.Single(writes.SelectMany(w => w.Upserts));
        Assert.Equal(Utc(2026, 3, 10, 0), written.ModifiedAt);
        Assert.Contains("\"Value\":2", written.ValuesJson, StringComparison.Ordinal);
        Assert.Equal(Utc(2026, 3, 10, 0), writes[^1].Watermark);
    }

    /// <summary>
    /// Подія з рядками в різних інтервалах проєктів (ключ — подія + час): рядок, який читає лише другий інтервал, не видаляється
    /// першим як «зниклий слот» — слоти звіряються з прочитаним усіма інтервалами. Слот, якого справді немає, — видаляється.
    /// </summary>
    /// <remarks>Мутація: звірка слотів по кожному інтервалу окремо — рядок 2026-09 видалено першим інтервалом.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-2")]
    public async Task Рядки_однієї_події_в_різних_інтервалах_проєктів_не_видаляються_як_зниклі_слоти()
    {
        IReadOnlyList<CalcSubjectProjectLink> links = [Year(1, 2025), Year(2, 2026)];
        var subject = Subject with { SourceQuery = WholeQuery, KeyColumns = ["EventId", "StartTime"] };
        var (handler, store, source, _) = Create(links: links, subject: subject);
        source.Rows =
        [
            Row("EV", Utc(2025, 2, 1, 0)),  // лише інтервал 2025
            Row("EV", Utc(2026, 9, 1, 0)),  // лише інтервал 2026
        ];
        var writes = Capture(store);
        await handler.SyncAsync(SubjectId, null, default);
        var stored = writes.SelectMany(w => w.Upserts)
            .Select(u => new CalcSubjectRowHead(u.RowKey, u.EventId, u.SourceTime, u.PeriodKey, u.ValuesHash))
            .ToList();
        Assert.Equal(2, stored.Count);

        // Другий синк: обидва рядки вже наші + слот тієї ж події, якого в джерелі більше немає.
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([.. stored, new CalcSubjectRowHead("EV;2025-05-01T00:00:00", "EV", Utc(2025, 5, 1, 0), 202505, "x")]);
        writes.Clear();

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(["EV;2025-05-01T00:00:00"], writes.SelectMany(w => w.DeleteKeys));
        Assert.Empty(writes.SelectMany(w => w.Upserts));
    }

    /// <summary>
    /// Зміна конфігурації потоку (тут — тексту запиту) скидає водяний знак: підпис стану несе відбиток конфігурації, старий знак
    /// не діє — діапазон читається повністю, а рядок, змінений до знаку, потрапляє в запис. Той самий запит — знак діє.
    /// </summary>
    /// <remarks>Мутація: підпис без відбитка — після зміни запиту читання йде зі старим знаком, «E1» не записано.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public async Task Зміна_запиту_скидає_водяний_знак()
    {
        const string before = SplitQuery + " AND Modified >= @Modified";
        const string after = SplitQuery + " AND Modified >= @Modified AND V > 0";
        var mark = Utc(2026, 6, 1, 0);
        IReadOnlyList<object?[]> rows = [Row("E1", Utc(2026, 3, 1, 0), Utc(2026, 5, 1, 0))];
        IReadOnlyList<CalcSubjectRowHead> heads = [new("E1", "E1", Utc(2026, 3, 1, 0), 202603, "x")];

        // Той самий запит: знак діє — E1 змінено до знаку, запису немає.
        var same = Create(subject: Subject with { SourceQuery = before });
        same.Source.Rows = rows;
        same.Store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(heads);
        same.Store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026], Subject with { SourceQuery = before }), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var sameWrites = Capture(same.Store);
        await same.Handler.SyncAsync(SubjectId, null, default);
        // ✎ злиття integ-pi-sync-live-load: власний запит читається без знаку, а знак застосовується до прочитаного (час зміни
        // рядка) — тож доказ «знак діє» — відсутність запису E1, а не параметр читання.
        Assert.Empty(sameWrites.SelectMany(w => w.Upserts));

        // Запит змінено, стан — від попереднього запиту: повне читання.
        var changed = Create(subject: Subject with { SourceQuery = after });
        changed.Source.Rows = rows;
        changed.Store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(heads);
        changed.Store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026], Subject with { SourceQuery = before }), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var writes = Capture(changed.Store);

        await changed.Handler.SyncAsync(SubjectId, null, default);

        Assert.All(changed.Source.Calls, c => Assert.Equal(CalcSubjectSyncHandler.NoWatermark, c.Parameters["Modified"]));
        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(Sig([Project2026], Subject with { SourceQuery = after }), writes[^1].RangeSignature);
        Assert.NotEqual(Sig([Project2026], Subject with { SourceQuery = before }), writes[^1].RangeSignature);

        // ✎ огляд L злиття (L2): знак — і в ПАРАМЕТРІ читання. Запит цілими інтервалами (WholeQuery) читає зміни зі знаком:
        // той самий запит — дельта з @Modified = знак; змінений — жодного читання зі знаком.
        const string wholeAfter = WholeQuery + " AND V > 0";
        var wholeSame = Create(subject: Subject with { SourceQuery = WholeQuery });
        wholeSame.Source.Rows = rows;
        wholeSame.Store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(heads);
        wholeSame.Store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026], Subject with { SourceQuery = WholeQuery }), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var wholeSameWrites = Capture(wholeSame.Store);
        await wholeSame.Handler.SyncAsync(SubjectId, null, default);
        Assert.Contains(wholeSame.Source.Calls, c => Equals(c.Parameters["Modified"], mark));
        Assert.Empty(wholeSameWrites.SelectMany(w => w.Upserts));

        var wholeChanged = Create(subject: Subject with { SourceQuery = wholeAfter });
        wholeChanged.Source.Rows = rows;
        wholeChanged.Store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(heads);
        wholeChanged.Store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            Sig([Project2026], Subject with { SourceQuery = WholeQuery }), mark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var wholeWrites = Capture(wholeChanged.Store);
        await wholeChanged.Handler.SyncAsync(SubjectId, null, default);
        Assert.DoesNotContain(wholeChanged.Source.Calls, c => Equals(c.Parameters["Modified"], mark));
        Assert.Equal(["E1"], wholeWrites.SelectMany(w => w.Upserts).Select(u => u.RowKey));
    }

    /// <summary>Зміна колонки зміни чи перевизначення запиту на сервері — та сама дія: знак попередньої конфігурації не діє.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Зміна_колонок_чи_перевизначення_скидає_водяний_знак(bool overrideAppeared)
    {
        var (handler, store, source, _) = Create();
        source.Overridden = overrideAppeared;
        var previous = overrideAppeared
            ? Sig([Project2026])                                                       // стан — до появи перевизначення
            : Sig([Project2026], stream: Stream with { ModifiedColumn = "Changed" });  // стан — з іншою колонкою зміни
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(previous, Utc(2026, 6, 1, 0), null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Rows = [Row("E1", Utc(2026, 3, 1, 0), Utc(2026, 5, 1, 0))];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead("E1", "E1", Utc(2026, 3, 1, 0), 202603, "x")]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.All(source.Calls, c => Assert.Equal(CalcSubjectSyncHandler.NoWatermark, c.Parameters["Modified"]));
        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(Sig([Project2026], overrideStamp: overrideAppeared ? "set" : null), writes[^1].RangeSignature);
    }

    /// <summary>
    /// Стан, записаний чинним main (підпис без відбитка конфігурації — чистий чи з хвостом незавершеного помісячного синку):
    /// «змінився один раз» — синк не падає, читає повністю з першого місяця й пише підпис нового формату; далі знак діє.
    /// </summary>
    /// <remarks>Мутація: хвіст старого підпису продовжується — перше читання дельти з квітня, «E1» (лютий) не записано.</remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    [InlineData("")]
    [InlineData("progress=2026-04-01T00:00:00.0000000;delta=2026-01-05T00:00:00.0000000;")]
    [InlineData("progress=2026-04-01T00:00:00.0000000;delta=-;")]
    public async Task Підпис_старого_формату_читається_повністю_один_раз(string tail)
    {
        var (handler, store, source, _) = Create();
        var old = SyncRange.Signature(SyncRange.Union([Project2026])) + tail;
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(old, Utc(2026, 6, 1, 0), null, null, "Failed", 0, 0, 0, 0, 0, null));
        source.Rows = [Row("E1", Utc(2026, 2, 1, 0), Utc(2026, 2, 2, 0))];
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns([new CalcSubjectRowHead("E1", "E1", Utc(2026, 2, 1, 0), 202602, "x")]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        Assert.Equal(Utc(2026, 1, 1, 0), source.RowInterval(0).FromUtc);
        Assert.Equal(12, source.RowCalls.Count);
        Assert.All(source.Calls, c => Assert.Equal(CalcSubjectSyncHandler.NoWatermark, c.Parameters["Modified"]));
        Assert.Equal(["E1"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(Sig([Project2026]), writes[^1].RangeSignature);

        // Наступний синк: підпис нового формату — знак діє.
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            writes[^1].RangeSignature, writes[^1].Watermark, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        source.Calls.Clear();
        writes.Clear();
        await handler.SyncAsync(SubjectId, null, default);
        Assert.All(source.RowCalls, c => Assert.Equal(Utc(2026, 2, 2, 0), c.Parameters["Modified"]));
        Assert.Empty(writes.SelectMany(w => w.Upserts));
    }

    /// <summary>
    /// Незавершений помісячний синк ВЛАСНОГО ділимого запиту продовжується з невдалого місяця: хвіст <c>progress=…;delta=…;</c>
    /// дописано після підпису з відбитком конфігурації, і повтор його розбирає.
    /// </summary>
    /// <remarks>Мутація: відбиток після хвоста — повтор починає з січня (перше читання дельти — не квітень).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public async Task Власний_запит_збій_посередині_і_повтор_продовжує_з_невдалого_місяця()
    {
        const string query = SplitQuery + " AND Modified >= @Modified";
        var subject = Subject with { SourceQuery = query };
        var (handler, store, source, _) = Create(subject: subject);
        var signature = Sig([Project2026], subject);
        var start = Utc(2026, 1, 1, 0);
        FirstBranchRows(source,
        [
            Row("E1", Utc(2026, 2, 10, 0), Utc(2026, 2, 11, 0)),
            Row("E3", Utc(2026, 6, 5, 0), Utc(2026, 2, 5, 0), 3m),
        ]);
        store.ListRowHeadsAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectRowHead("E1", "E1", Utc(2026, 2, 10, 0), 202602, "x"),
            new CalcSubjectRowHead("E3", "E3", Utc(2026, 6, 5, 0), 202606, "x"),
        ]);
        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSyncStateInfo(signature, start, null, null, "Succeeded", 0, 0, 0, 0, 0, null));
        var failing = true;
        // ✎ злиття integ-pi-sync-live-load: власний запит читається без знаку (знак — до прочитаного), тож збій — на будь-якому
        // читанні квітня.
        source.BeforeRead = (_, interval, _) => failing && interval.FromUtc.Month == 4
            ? throw new InvalidOperationException("Command timeout has expired")
            : Task.CompletedTask;
        var writes = Capture(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.SyncAsync(SubjectId, null, default));

        Assert.Equal(3, writes.Count); // січень, лютий, березень записано
        Assert.Equal(new SyncProgress(Utc(2026, 4, 1, 0), start), SyncProgress.Parse(writes[^1].RangeSignature, signature));
        Assert.StartsWith(signature + SyncProgress.Mark, writes[^1].RangeSignature, StringComparison.Ordinal);

        store.FindSyncStateAsync(SubjectId, Arg.Any<CancellationToken>()).Returns(new CalcSubjectSyncStateInfo(
            writes[^1].RangeSignature, writes[^1].Watermark, null, null, "Failed", 0, 0, 0, 0, 0, null));
        failing = false;
        source.Calls.Clear();
        writes.Clear();

        await handler.SyncAsync(SubjectId, null, default);

        // ✎ злиття integ-pi-sync-live-load: повтор читає лише квітень–грудень (9 місяців × 2 гілки) і записаних місяців не
        // перечитує; звірку ID продовжений синк відкладає до наступного повного (DESIGN fx-pi-sync-reconcile-24-months).
        Assert.Equal(18, source.Calls.Count);
        Assert.Equal(Utc(2026, 4, 1, 0), (DateTime)source.Calls[0].Parameters["PeriodStart"]!);
        Assert.All(source.Calls, c => Assert.True((DateTime)c.Parameters["PeriodStart"]! >= Utc(2026, 4, 1, 0)));
        Assert.Equal(["E3"], writes.SelectMany(w => w.Upserts).Select(u => u.RowKey));
        Assert.Equal(signature, writes[^1].RangeSignature);
    }

    /// <summary>
    /// Рядки з ключем, що повторився в одному читанні, зливаються (лишається останній) — і їхня кількість тепер у повідомленні
    /// стану синку; без дублікатів повідомлення про них немає.
    /// </summary>
    /// <remarks>Мутація: лічильник дублікатів відкинуто (як до правки) — у повідомленні його немає.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-5")]
    public async Task Кількість_злитих_дублікатів_ключів_у_повідомленні_стану()
    {
        var (handler, store, source, _) = Create(subject: Subject with { SourceQuery = SplitQuery });
        FirstBranchRows(source,
        [
            Row("E1", Utc(2026, 3, 1, 0), value: 1m),
            Row("E1", Utc(2026, 3, 1, 0), value: 2m),
            Row("E1", Utc(2026, 3, 1, 0), value: 3m),
            Row("E2", Utc(2026, 4, 1, 0)),
        ]);
        var writes = Capture(store);

        await handler.SyncAsync(SubjectId, null, default);

        var upserts = writes.SelectMany(w => w.Upserts).ToList();
        Assert.Equal(["E1", "E2"], upserts.Select(u => u.RowKey));
        Assert.Contains("\"Value\":3", upserts[0].ValuesJson, StringComparison.Ordinal);
        Assert.Contains("2 rows with a repeated row key merged", writes[^1].Message, StringComparison.Ordinal);

        FirstBranchRows(source, [Row("E1", Utc(2026, 3, 1, 0)), Row("E2", Utc(2026, 4, 1, 0))]);
        writes.Clear();
        await handler.SyncAsync(SubjectId, null, default);
        Assert.DoesNotContain("repeated row key", writes[^1].Message ?? string.Empty, StringComparison.Ordinal);
    }
}
