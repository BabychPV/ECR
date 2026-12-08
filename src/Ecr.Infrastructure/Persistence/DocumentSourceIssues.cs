// src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// B80 (N4, R3.2): проблеми джерела документа-споживача зв'язки <c>ApprovedOnly</c> — спільне тіло панелі проблем
/// розрахунку (<see cref="DocumentSourceMonthGate.ListSourceIssuesAsync"/>) і правила узгодженості
/// <c>STALE_APPROVED_DEPENDENT</c> (<c>StaleApprovedDependentCheck</c>).
/// </summary>
/// <remarks>
/// <para>
/// Ті самі правила, що ворота подання N2b (<see cref="DocumentSourceMonthGate.FindUnapprovedSourceMonthAsync"/>): зв'язки
/// споживача в стані <c>ApprovedOnly</c> (<see cref="DocumentSourceMonthGate.ConsumerBindingsAsync"/>), читання з
/// документа (явний ключ перекриває біт), обраний документ року (<see cref="DocumentSourceStore"/>), затверджені
/// місяці (<see cref="DocumentSourceGate.ApprovedMonthTimesAsync"/>, лише оригінал аркуша; кілька таблиць — місяць
/// затверджено, якщо затверджено будь-яку, момент — найпізніший).
/// </para>
/// <para>
/// ⚠ Затвердження місяця СПОЖИВАЧА — на рівні документ × період: період затверджено, якщо стани оригіналів УСІХ його
/// аркушів (<c>SheetCopyId = null</c>) є і всі <c>Approved</c>; момент — НАЙРАНІШИЙ <c>ApprovedAt</c> серед них
/// (консервативно: аркуш, затверджений раніше за повторне затвердження джерела, уже застарів). Копії аркушів не
/// враховуються. Місяці періоду — за періодичністю проєкту споживача (<see cref="DocumentSourceGate.OwnedMonths"/>).
/// </para>
/// <para>
/// ⛔ За <c>Any</c> — один дрібний запит (чи є хоч одна зв'язка <c>ApprovedOnly</c>) і нічого більше.
/// </para>
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="graph">Граф залежностей документів: споживачі зв'язки (B179 L6; ручний перелік не читається).</param>
internal sealed class DocumentSourceIssues(EcrDbContext db, IDependencyGraphProvider graph)
{
    /// <summary>Причина <c>SourceChangedAfterApproval</c>: місяць джерела зараз не затверджено.</summary>
    public const string ReasonNotApproved = "notApproved";

    /// <summary>Причина <c>SourceChangedAfterApproval</c>: місяць джерела затверджено пізніше за споживача.</summary>
    public const string ReasonReapproved = "reapproved";

    // ✎ hse400-direct-ref P2: ключ — шаблон-джерело, рік і проєкт вибору (null — усі проєкти, зв'язка).
    private readonly Dictionary<(int SourceTemplateId, int Year, int? ProjectId), SourceYear?> years = [];
    private readonly Dictionary<long, (string ProjectCode, string DocumentKey)> sources = [];
    private readonly Dictionary<(long DocumentId, int PeriodKey, DateTime Since, long ConsumerId, int ConsumerPeriod), DateTime?> changes = [];
    private readonly Dictionary<(long DocumentId, int PeriodKey), RecordedState> seen = [];
    private readonly Dictionary<(long DocumentId, int PeriodKey), string> now = [];
    private (bool ApprovedOnly, bool Any)? kindsCache;

    /// <summary>✎ F5-R (D-570): причина <c>SourceChangedAfterApproval</c> за <c>Any</c> — дані місяця джерела змінено після затвердження.</summary>
    public const string ReasonChanged = "changed";

    /// <summary>
    /// Чи є хоч одне джерело в стані <c>ApprovedOnly</c> — дрібна перевірка, за <c>Any</c> єдина. ✎ hse400-direct-ref P2: зв'язка
    /// B80 або шаблон без зв'язки з налаштуванням <c>cfg.Template.SourceState</c> (пряме посилання).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<bool> AnyApprovedOnlyAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Templates.AsNoTracking()
            .AnyAsync(t => t.SourceState == DocumentSourceState.ApprovedOnly, ct).ConfigureAwait(false);
    }

    /// <summary>Проблеми джерела документа за періоди.</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="owners">Уже прочитані власники періодів; <c>null</c> — читати.</param>
    /// <returns>За зростанням періоду й місяця; без повторів (кілька зв'язок одного місяця — один рядок).</returns>
    /// <remarks>
    /// ✎ F5-R (D-570, рішення людини P-1122-4): і зв'язки в стані <c>Any</c> — для ЗАТВЕРДЖЕНОГО періоду споживача, чиї дані
    /// місяця джерела змінено після затвердження (<see cref="SourceChangedAtAsync"/>): каскад затверджений аркуш не
    /// переписує (D-493/D-510), тож без позначки місяць мовчки лишався б зі старими числами. Жоден період не
    /// затверджено, а зв'язок <c>ApprovedOnly</c> немає — далі станів запитів немає.
    /// </remarks>
    public async Task<List<SourceIssueFinding>> ListAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct,
        IReadOnlyCollection<OwnTemplate>? owners = null)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        if (periodKeys.Count == 0)
        {
            return [];
        }

        var kinds = await BindingKindsAsync(ct).ConfigureAwait(false);
        if (!kinds.ApprovedOnly && !kinds.Any)
        {
            return [];
        }

        var keys = periodKeys.Distinct().Order().ToList();
        var states = await db.ApprovalStates.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.SheetCopyId == null && keys.Contains(s.PeriodKey))
            .Select(s => new { s.Id, s.PeriodKey, s.Status, s.ApprovedAt })
            .ToListAsync(ct).ConfigureAwait(false);

        bool Approved(int periodKey)
        {
            var own = states.Where(s => s.PeriodKey == periodKey).ToList();
            return own.Count > 0 && own.TrueForAll(s => s.Status == DocumentStatus.Approved);
        }

        // ✎ F5-R: лише Any — потрібен хоч один затверджений період, інакше проблем Any бути не може.
        if (!kinds.ApprovedOnly && !keys.Exists(Approved))
        {
            return [];
        }

        // ✎ B80 N5 (F13): зв'язки споживача для ВСІХ періодів — один прохід поза циклом (раніше 2 запити на період).
        var bindingsByPeriod = await DocumentSourceMonthGate
            .ConsumerBindingsByPeriodAsync(db, graph, documentId, keys, ct, includeAny: kinds.Any, owners).ConfigureAwait(false);

        var findings = new List<SourceIssueFinding>();
        foreach (var periodKey in keys)
        {
            if (!bindingsByPeriod.TryGetValue(periodKey, out var bindings) || bindings.Count == 0)
            {
                continue;
            }

            var own = states.Where(s => s.PeriodKey == periodKey).ToList();
            var approved = Approved(periodKey);
            var approvedAt = approved ? own.Min(s => s.ApprovedAt) : null;
            var stateId = own.Count == 0 ? (long?)null : own.Min(s => s.Id);
            var year = periodKey / 100;

            foreach (var binding in bindings)
            {
                if (binding.State == DocumentSourceState.Any && approvedAt is null)
                {
                    continue;
                }

                // A5: документа-джерела за рік немає — рядки довідника, як доти; проблеми немає.
                // ✎ Огляд b11 №5 (LOW 1): але якщо чинний прогін споживача ЧИТАВ джерело цієї зв'язки за рік (ключ у записаному
                // стані), а тепер його немає (документ видалено) — числа змінилися: позначка за кожен місяць періоду.
                // ✎ hse400-direct-ref P2: ключ — шаблон-джерело; лише пряме посилання — документ проєкту споживача.
                var source = await SourceYearAsync(binding, year, ct).ConfigureAwait(false);
                if (source is null)
                {
                    if (binding.State == DocumentSourceState.Any
                        && await VanishedSourceAsync(binding.Link.StatePrefix, year, documentId, periodKey, ct).ConfigureAwait(false) is { } vanished)
                    {
                        var gone = vanished > 0 ? await SourceFactsAsync(vanished, ct).ConfigureAwait(false) : (ProjectCode: string.Empty, DocumentKey: string.Empty);
                        findings.AddRange(DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100).Select(month =>
                            new SourceIssueFinding(
                                new SourceIssueRow(
                                    ISourceIssueReader.SourceChangedAfterApproval, periodKey, month, (year * 100) + month, vanished,
                                    gone.ProjectCode, gone.DocumentKey, null, approvedAt, null),
                                ReasonChanged,
                                stateId)));
                    }

                    continue;
                }

                foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100))
                {
                    string? kind;
                    string? reason;
                    DateTime? sourceApprovedAt = null;
                    DateTime? changedAt = null;
                    if (binding.State == DocumentSourceState.Any)
                    {
                        // ✎ W15z M7 (огляд b11-2, b11 №3): правка, яку вже містять числа періоду споживача (Id не вищий за
                        // межу входів чинного прогону документа — InputsCellChangeWatermark), — не «змінено після». Доти
                        // повторне затвердження протягом 5 хв після правки джерела (повернути → F9 → подати → затвердити)
                        // лишалося позначеним назавжди. Межа — без годинників: Id закоміченого журналу, а не ChangedAt (мітка
                        // початку транзакції правки, годинник Api) проти StartedAt (годинник воркера); прогін, що не
                        // перерахував затверджене (перенесення, пропуск), межі не піднімає — і копії аркушів теж.
                        changedAt = await SourceChangedAtAsync(source, year, month, approvedAt!.Value, documentId, periodKey, ct).ConfigureAwait(false);

                        // ✎ P-1123-20: зміни джерела БЕЗ aud.CellChange (видалення рядка подією чи людиною, новий актуальний
                        // прогін джерела з іншими F_<X>) — стан джерела зараз ≠ стану, який бачив чинний прогін споживача.
                        // ✎ Огляд b11 №5 (HIGH): стан «невідомо» (збій знімка, без графа, чинний прогін усього проєкту) — змінено;
                        // стан прогону до міграції (NULL) — за рішенням людини P-1123-21 (LegacyStateMeansChanged).
                        var changed = changedAt is not null
                                      || await SourceStateChangedAsync(binding.Link.StatePrefix, source, year, month, documentId, periodKey, ct).ConfigureAwait(false);

                        (kind, reason) = !changed
                            ? (null, null)
                            : (ISourceIssueReader.SourceChangedAfterApproval, ReasonChanged);
                    }
                    else
                    {
                        var sourceApproved = source.Approved.TryGetValue(month, out var at);
                        sourceApprovedAt = sourceApproved ? at : null;
                        (kind, reason) = Classify(approved, approvedAt, sourceApproved, at);
                    }

                    if (kind is null)
                    {
                        continue;
                    }

                    var facts = await SourceFactsAsync(source.DocumentId, ct).ConfigureAwait(false);
                    findings.Add(new SourceIssueFinding(
                        new SourceIssueRow(
                            kind, periodKey, month, (year * 100) + month, source.DocumentId, facts.ProjectCode,
                            facts.DocumentKey, sourceApprovedAt, approvedAt, changedAt),
                        reason,
                        stateId));
                }
            }
        }

        return [.. findings.DistinctBy(f => (f.Row.Kind, f.Row.PeriodKey, f.Row.MonthNumber))];
    }

    /// <summary>
    /// ✎ P-1123-20: стан джерел документа-споживача <paramref name="documentId"/> за роки <paramref name="years"/> — те, що
    /// записує прогін споживача на старті (<c>CalculationRun.SourceStateJson</c>): для кожної зв'язки <c>Any</c> з читанням із
    /// документа — обраний документ-джерело року і відбиток кожного його періоду-власника місяця (<see cref="SourceStatesAsync(SourceYear, IReadOnlyCollection{int}, CancellationToken)"/>).
    /// </summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="years">Роки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>JSON <c>{"{зв'язка}:{документ}:{період}": "{відбиток}"}</c> (порожній об'єкт — джерел немає).</returns>
    /// <remarks>
    /// ⛔ Що читає споживач (<see cref="Hse400CompositionReader"/>): лише екземпляри ОРИГІНАЛУ таблиць зв'язки обраного
    /// документа (<c>SheetCopyId = NULL</c>) — комірки рядків і розрахункові <c>F_&lt;X&gt;</c> актуальних прогонів; ні
    /// копій аркушів, ні полів шапки (інших відображень зв'язки, ніж склад HSE400, немає — <c>MappingKind</c>). Тому
    /// додавання/видалення копії й шапка в стан не входять — числа споживача від них не залежать.
    /// </remarks>
    internal async Task<string> SourceStatesJsonAsync(long documentId, IReadOnlyCollection<int> years, CancellationToken ct)
    {
        var states = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var periodKeys = years.SelectMany(y => Enumerable.Range(1, 12).Select(m => (y * 100) + m)).ToList();
        var kinds = await BindingKindsAsync(ct).ConfigureAwait(false);
        if (kinds.Any && periodKeys.Count > 0)
        {
            var bindingsByPeriod = await DocumentSourceMonthGate
                .ConsumerBindingsByPeriodAsync(db, graph, documentId, periodKeys, ct, includeAny: true).ConfigureAwait(false);
            var done = new HashSet<(int Source, int Year)>();
            foreach (var (periodKey, bindings) in bindingsByPeriod)
            {
                foreach (var binding in bindings.Where(b => b.State == DocumentSourceState.Any))
                {
                    var year = periodKey / 100;
                    if (!done.Add((binding.Id, year)) || await SourceYearAsync(binding, year, ct).ConfigureAwait(false) is not { } source)
                    {
                        continue;
                    }

                    var owners = Enumerable.Range(1, 12).Select(m => OwnerPeriod(source.PeriodKind, year, m)).Distinct().ToList();
                    foreach (var (owner, state) in await SourceStatesAsync(source, owners, ct).ConfigureAwait(false))
                    {
                        states[StateKey(binding.Link.StatePrefix, source.DocumentId, owner)] = state;
                    }
                }
            }
        }

        return System.Text.Json.JsonSerializer.Serialize(states);
    }

    /// <summary>
    /// Ключ стану джерела: джерело (<see cref="SourceLink.StatePrefix"/> — id зв'язки, як доти, чи <c>t{шаблон}</c>), документ і
    /// період-власник.
    /// </summary>
    private static string StateKey(string source, long documentId, int periodKey)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{source}:{documentId}:{periodKey}");

    /// <summary>
    /// ✎ Огляд b11 №5 (HIGH): стан «невідомо» — знімок не вдався (збій, без графа). Записується явно, а не <c>NULL</c>, і
    /// означає «змінено» (позначка): невідомий стан ніколи не гасить позначки.
    /// </summary>
    internal const string UnknownState = "?";

    /// <summary>
    /// ✎ Рішення людини P-1123-21 (24.11, варіант A): прогін ДО міграції (<c>SourceStateJson</c> = <c>NULL</c>) для споживача
    /// зв'язки <c>Any</c> з обраним джерелом — «змінено» (позначка), без заповнення стану заднім числом. ЄДИНЕ місце рішення.
    /// </summary>
    internal static bool LegacyStateMeansChanged => true;

    /// <summary>Записаний стан чинного прогону споживача: відомий (словник), невідомий або прогін до міграції.</summary>
    private sealed record RecordedState(Dictionary<string, string>? Known, bool Legacy);

    /// <summary>
    /// Стан, який бачив чинний прогін ДОКУМЕНТА-споживача за період. Немає такого прогону, або чинний прогін усього проєкту
    /// (<c>DocumentId = NULL</c>) новіший за нього — «невідомо» (числа періоду дав прогін, що стану не записує).
    /// </summary>
    private async Task<RecordedState> RecordedAsync(long consumerId, int consumerPeriod, CancellationToken ct)
    {
        if (seen.TryGetValue((consumerId, consumerPeriod), out var cached))
        {
            return cached;
        }

        var runs = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == consumerId
                join r in db.CalculationRuns.AsNoTracking() on d.ProjectId equals r.ProjectId
                where r.PeriodKey == consumerPeriod && r.Status == Ecr.Domain.Entities.Calculations.CalculationRun.CurrentStatus
                      && (r.DocumentId == consumerId || r.DocumentId == null)
                select new { r.Id, r.DocumentId, r.SourceStateJson })
            .ToListAsync(ct).ConfigureAwait(false);
        var own = runs.Where(r => r.DocumentId == consumerId).MaxBy(r => r.Id);
        RecordedState result;
        if (own is null || runs.Exists(r => r.DocumentId == null && r.Id > own.Id))
        {
            result = new RecordedState(null, Legacy: false);
        }
        else if (own.SourceStateJson is null)
        {
            result = new RecordedState(null, Legacy: true);
        }
        else if (string.Equals(own.SourceStateJson, UnknownState, StringComparison.Ordinal))
        {
            result = new RecordedState(null, Legacy: false);
        }
        else
        {
            result = new RecordedState(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(own.SourceStateJson), Legacy: false);
        }

        seen[(consumerId, consumerPeriod)] = result;
        return result;
    }

    /// <summary>
    /// ✎ Огляд b11 №5 (LOW 1): документ-джерело зв'язки за рік, який ЧИТАВ чинний прогін споживача (ключ у відомому стані),
    /// а тепер не обраний ніякий; <c>null</c> — не читав. ✎ Огляд b11 №5 (залишок): стан невідомий чи прогін до міграції
    /// (P-1123-21: «змінено») — <c>0</c> (джерело невідоме): той прогін міг читати джерело, яке потім видалили, тож позначка
    /// (хибна тривога допустима — зникне після прогону документа, що запише стан).
    /// </summary>
    private async Task<long?> VanishedSourceAsync(string source, int year, long consumerId, int consumerPeriod, CancellationToken ct)
    {
        var recorded = await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false);
        if (recorded.Known is null)
        {
            return !recorded.Legacy || LegacyStateMeansChanged ? 0L : null;
        }

        var prefix = source + ":";
        foreach (var key in recorded.Known.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var parts = key.Split(':');
            if (parts.Length == 3
                && long.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var doc)
                && int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var period)
                && period / 100 == year)
            {
                return doc;
            }
        }

        return null;
    }

    /// <summary>
    /// ✎ P-1123-20: чи стан місяця <paramref name="month"/> джерела зараз інший, ніж бачив чинний прогін споживача
    /// (<c>SourceStateJson</c>). ✎ Огляд b11 №5: стан невідомий (<see cref="UnknownState"/>, немає документного прогону, новіший
    /// прогін усього проєкту) — так; прогін до міграції (<c>NULL</c>) — <see cref="LegacyStateMeansChanged"/> (P-1123-21: так);
    /// джерела в записі немає (тоді його не було) — так.
    /// </summary>
    private async Task<bool> SourceStateChangedAsync(
        string sourceKey, SourceYear source, int year, int month, long consumerId, int consumerPeriod, CancellationToken ct)
    {
        var recorded = await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false);
        if (recorded.Known is null)
        {
            return !recorded.Legacy || LegacyStateMeansChanged;
        }

        // ✎ Огляд b11 №5 (LOW 2): усі періоди-власники джерела за рік — одним запитом на документ-джерело.
        var owner = OwnerPeriod(source.PeriodKind, year, month);
        if (!now.TryGetValue((source.DocumentId, owner), out var current))
        {
            var owners = Enumerable.Range(1, 12).Select(m => OwnerPeriod(source.PeriodKind, year, m)).Distinct().ToList();
            var states = await SourceStatesAsync(source, owners, ct).ConfigureAwait(false);
            foreach (var each in owners)
            {
                now[(source.DocumentId, each)] = states.GetValueOrDefault(each) ?? string.Empty;
            }

            current = now[(source.DocumentId, owner)];
        }

        return !recorded.Known.TryGetValue(StateKey(sourceKey, source.DocumentId, owner), out var was)
               || !string.Equals(was, current, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ P-1123-20: відбиток кожного періоду <paramref name="periodKeys"/> документа-джерела — одним запитом: рядки
    /// оригіналів таблиць зв'язки (кількість і сума <c>RowVersion</c> невидалених: видалення рядка, вставка, будь-який
    /// запис) і хеш розрахункових <c>F_&lt;X&gt;</c> (екземпляр, рядок, код, значення) актуальних прогонів документа за
    /// період (правило <see cref="CurrentRunSelection"/>: власний документний, інакше прогін усього проєкту). Порожній
    /// перерахунок з тими самими числами хеша не міняє.
    /// </summary>
    private async Task<Dictionary<int, string>> SourceStatesAsync(SourceYear source, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // ⚡ b32 docopen-followup: submission-target читає це на КОЖЕН аркуш (×20 на відкритті річного документа), а відбиток
        // рахується ≈ 85 мс. Відбиток джерела — один на документ × періоди × таблиці, поки не змінився його ТОКЕН (нижче): тому
        // читач без транзакції бере готовий, а чужий запис (рядки, результати, прогони) токен змінює й відбиток рахується знову.
        var cacheKey = (source.DocumentId, string.Join(',', periodKeys), string.Join(',', source.TableIds));
        string? token = null;
        if (db.Database.CurrentTransaction is null)
        {
            // ✎ perf-live-doc96: у пакеті цілей подання (20 аркушів річного документа) токен — один на пакет, а не на аркуш
            // (≈ 22 мс × 20); поза пакетом — як і раніше, на кожен виклик.
            var memo = Ecr.Application.Ports.ReadBatchMemo.Current;
            token = memo is null
                ? await StateTokenAsync(source, periodKeys, ct).ConfigureAwait(false)
                : await memo.GetOrAddAsync(
                        $"source-state-token|{cacheKey.DocumentId}|{cacheKey.Item2}|{cacheKey.Item3}",
                        () => StateTokenAsync(source, periodKeys, ct))
                    .ConfigureAwait(false);
            if (StateCache.TryGetValue(cacheKey, out var hit) && string.Equals(hit.Token, token, StringComparison.Ordinal))
            {
                return hit.States;
            }
        }

        Interlocked.Increment(ref stateComputations);

        // ⚠ SQL Server 2016 (SqlServer2016FloorTests): без STRING_AGG — рядки F_ повертаються тим самим запитом, хеш — тут.
        var rows = await db.Database
            .SqlQueryRaw<SourceStateRow>(
                """
                SELECT p.Period AS Period, N'R' AS Kind, CONCAT(rs.Cnt, ':', rs.Sm) AS Value, CAST(0 AS bigint) AS Instance
                  FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                FROM doc.TableRow AS r
                               WHERE r.IsDeleted = 0 AND r.PeriodKey = p.Period
                                 AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                                            WHERE i.DocumentId = @doc AND i.SheetCopyId IS NULL
                                                              AND i.TableDefId IN (SELECT CAST(t.[value] AS int) FROM OPENJSON(@tables) AS t))) AS rs
                UNION ALL
                SELECT res.PeriodKey, N'F',
                       CONCAT(res.TableInstanceId, N'|', res.SourceRowKey, N'|', res.OutputCode, N'|', CONVERT(nvarchar(80), res.[Value])),
                       res.TableInstanceId
                  FROM calc.CalculationRun AS cr
                  JOIN calc.CalculationResult AS res ON res.CalculationRunId = cr.Id
                 WHERE cr.Status = N'Current'
                   AND res.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                   AND (cr.DocumentId = @doc
                        OR (cr.DocumentId IS NULL
                            AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)
                            AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                                             WHERE own.Status = N'Current' AND own.DocumentId = @doc AND own.PeriodKey = res.PeriodKey)))
                   AND res.DocumentId = @doc AND res.SourceRowKey LIKE N'F[_]%'
                """,
                new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(periodKeys)),
                new Microsoft.Data.SqlClient.SqlParameter("@tables", System.Text.Json.JsonSerializer.Serialize(source.TableIds)))
            .ToListAsync(ct).ConfigureAwait(false);

        // ⚡ b32 docopen-followup: екземпляри оригіналу таблиць зв'язки — окремим дрібним запитом, а відбір рядків `F_` — тут:
        // підзапит `TableInstanceId IN (…)` усередині запиту результатів планувався вкладеними циклами (≈ 25 тис. пошуків
        // на 3,6 тис. рядків, ≈ 350 мс на кожен виклик submission-target). Склад відбитка той самий.
        var instances = (await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == source.DocumentId && i.SheetCopyId == null && source.TableIds.Contains(i.TableDefId))
                .Select(i => i.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();

        var result = new Dictionary<int, string>();
        foreach (var period in rows.Where(r => r.Kind == "R"))
        {
            var results = rows.Where(r => r.Kind == "F" && r.Period == period.Period && instances.Contains(r.Instance)).Select(r => r.Value).Order(StringComparer.Ordinal);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(string.Join('\n', results))));
            result[period.Period] = period.Value + "|" + hash;
        }

        if (token is not null)
        {
            if (StateCache.Count >= StateCacheLimit)
            {
                StateCache.Clear();
            }

            StateCache[cacheKey] = (token, result);
        }

        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long DocumentId, string Periods, string Tables), (string Token, Dictionary<int, string> States)> StateCache = new();
    private const int StateCacheLimit = 256;
    private static long stateComputations;

    /// <summary>Скільки разів відбиток стану джерела справді рахувався (не взято з кешу) — лічильник для тестів.</summary>
    internal static long StateComputations => Interlocked.Read(ref stateComputations);

    /// <summary>Скидає кеш відбитків стану джерела (тести).</summary>
    internal static void ClearStateCache() => StateCache.Clear();

    /// <summary>
    /// ⚡ b32 docopen-followup: токен чинності відбитка стану джерела — усе, від чого той залежить, у дешевому вигляді:
    /// штамп рядків оригіналів таблиць за період (<c>R</c>; той самий, що в відбитку), кількість і найбільший Id розрахункових
    /// результатів документа за період (<c>C</c>; результат лише додається й видаляється, значення не правиться) і чинні
    /// прогони документа чи проєкту за період (<c>U</c>; новий чинний прогін — інші Id). Токен читається ДО відбитка: запис між
    /// ними лише зробить токен застарілим і наступне читання порахує знову.
    /// </summary>
    private async Task<string> StateTokenAsync(SourceYear source, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQueryRaw<TokenRow>(
                """
                SELECT CONCAT(N'R', p.Period, N'=', rs.Cnt, N':', rs.Sm) AS Value
                  FROM (SELECT CAST(j.[value] AS int) AS Period FROM OPENJSON(@periods) AS j) AS p
                 OUTER APPLY (SELECT COUNT_BIG(*) AS Cnt, SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS Sm
                                FROM doc.TableRow AS r
                               WHERE r.IsDeleted = 0 AND r.PeriodKey = p.Period
                                 AND r.TableInstanceId IN (SELECT i.Id FROM doc.TableInstance AS i
                                                            WHERE i.DocumentId = @doc AND i.SheetCopyId IS NULL
                                                              AND i.TableDefId IN (SELECT CAST(t.[value] AS int) FROM OPENJSON(@tables) AS t))) AS rs
                UNION ALL
                SELECT CONCAT(N'C', res.PeriodKey, N'=', COUNT_BIG(*), N':', MAX(res.Id))
                  FROM calc.CalculationResult AS res
                 WHERE res.DocumentId = @doc AND res.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                 GROUP BY res.PeriodKey
                UNION ALL
                SELECT CONCAT(N'U', cr.PeriodKey, N'=', cr.Id)
                  FROM calc.CalculationRun AS cr
                 WHERE cr.Status = N'Current'
                   AND cr.PeriodKey IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@periods) AS j)
                   AND (cr.DocumentId = @doc
                        OR (cr.DocumentId IS NULL AND cr.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @doc)))
                """,
                new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                new Microsoft.Data.SqlClient.SqlParameter("@periods", System.Text.Json.JsonSerializer.Serialize(periodKeys)),
                new Microsoft.Data.SqlClient.SqlParameter("@tables", System.Text.Json.JsonSerializer.Serialize(source.TableIds)))
            .ToListAsync(ct).ConfigureAwait(false);

        return string.Join('|', rows.Select(r => r.Value).Order(StringComparer.Ordinal));
    }

    /// <summary>Рядок токена чинності відбитка стану джерела.</summary>
    private sealed record TokenRow(string Value);

    /// <summary>Рядок відбитка стану джерела: <c>R</c> — штамп рядків періоду, <c>F</c> — один розрахунковий результат.</summary>
    private sealed record SourceStateRow(int Period, string Kind, string Value, long Instance);

    /// <summary>
    /// ✎ F5-R (D-570): запас перед моментом затвердження споживача. Момент затвердження (<c>ApprovedAt</c>) береться ДО
    /// читання воріт F5, а момент правки джерела (<c>aud.CellChange.ChangedAt</c>) — на початку транзакції правки: правка,
    /// що закомічена між воротами й комітом затвердження, може мати мітку трохи раніше за <c>ApprovedAt</c>. Сумнів — у бік
    /// позначки (D-567 (3)): правка джерела за цей запас ДО затвердження теж позначається («перегляньте»).
    /// </summary>
    internal static readonly TimeSpan ApprovalRaceMargin = TimeSpan.FromMinutes(5);

    /// <summary>
    /// ✎ F5-R (D-570): коли востаннє змінено дані місяця <paramref name="month"/> обраного документа-джерела в таблицях зв'язки
    /// (журнал комірок, період-власник місяця за періодичністю проєкту джерела) ПІСЛЯ <paramref name="approvedAt"/>
    /// мінус <see cref="ApprovalRaceMargin"/>; <c>null</c> — не змінено. Позначки помилок формул (<c>CalcError*</c>) — не
    /// зміна чисел. Один запит (ключ <c>IX_CellChange_DocPeriodChanged</c>), кеш на документ × період × поріг.
    /// </summary>
    /// <remarks>✎ W15z M7 (огляд b11 №3): правки з <c>Id</c> ≤ межі входів чинного прогону документа-споживача <paramref name="consumerId"/> за
    /// період <paramref name="consumerPeriod"/> (<c>InputsCellChangeWatermark</c>) числа споживача вже містять — не рахуються. Межа —
    /// підзапитом у тому самому запиті (нуль додаткових звернень); немає прогону чи межі — 0 (рахується кожна правка).
    /// ⛔ Лише ЧИННИЙ прогін осі документа: прогін, що став чинним ПІСЛЯ затвердження, затверджених аркушів (оригіналів і копій) не
    /// переписує й переносить їхні результати — його межа за побудовою не вища за межу прогону, чиї числа затверджено
    /// (<c>RecalculationJob.EffectiveInputsWatermark</c>). Тому «завершився до затвердження» годинником не перевіряється, а
    /// витіснений прогін (його прибирає SupersededResultsPurger) не потрібен.</remarks>
    private async Task<DateTime?> SourceChangedAtAsync(
        SourceYear source, int year, int month, DateTime approvedAt, long consumerId, int consumerPeriod, CancellationToken ct)
    {
        var owner = OwnerPeriod(source.PeriodKind, year, month);
        var since = approvedAt - ApprovalRaceMargin;
        if (changes.TryGetValue((source.DocumentId, owner, since, consumerId, consumerPeriod), out var cached))
        {
            return cached;
        }

        source.ColumnIds ??= await db.ColumnDefs.AsNoTracking()
            .Where(c => source.TableIds.Contains(c.TableDefId))
            .Select(c => c.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var found = await db.Database
            .SqlQueryRaw<DateTime?>(
                """
                SELECT MAX(c.ChangedAt) AS Value
                  FROM aud.CellChange AS c
                 WHERE c.DocumentId = @doc AND c.PeriodKey = @period AND c.ChangedAt > @since
                   AND c.Id > ISNULL((SELECT MAX(r.InputsCellChangeWatermark) FROM calc.CalculationRun AS r
                                       WHERE r.DocumentId = @consumer AND r.PeriodKey = @consumerPeriod AND r.Status = N'Current'), 0)
                   AND c.Origin NOT IN (N'CalcError', N'CalcErrorResolved')
                   AND c.ColumnDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON(@columns) AS j)
                """,
                new Microsoft.Data.SqlClient.SqlParameter("@doc", source.DocumentId),
                new Microsoft.Data.SqlClient.SqlParameter("@period", owner),
                new Microsoft.Data.SqlClient.SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = since },
                new Microsoft.Data.SqlClient.SqlParameter("@consumer", consumerId),
                new Microsoft.Data.SqlClient.SqlParameter("@consumerPeriod", consumerPeriod),
                new Microsoft.Data.SqlClient.SqlParameter("@columns", System.Text.Json.JsonSerializer.Serialize(source.ColumnIds)))
            .ToListAsync(ct).ConfigureAwait(false);

        var result = found.FirstOrDefault() is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : (DateTime?)null;
        changes[(source.DocumentId, owner, since, consumerId, consumerPeriod)] = result;
        return result;
    }

    /// <summary>Період-власник місяця за періодичністю проєкту (те саме правило, що <see cref="DocumentSourceGate.OwnedMonths"/>).</summary>
    internal static int OwnerPeriod(PeriodKind kind, int year, int month) => (year * 100) + kind switch
    {
        PeriodKind.Yearly => 1,
        PeriodKind.Quarterly => (((month - 1) / 3) * 3) + 1,
        _ => month,
    };

    /// <summary>
    /// Які стани мають джерела (з читанням із документа для <c>Any</c>); кеш на екземпляр. ✎ hse400-direct-ref P2: джерела —
    /// <see cref="SourceLinks"/> (зв'язка B80 до P4 і шаблони прямого посилання за графом).
    /// </summary>
    private async Task<(bool ApprovedOnly, bool Any)> BindingKindsAsync(CancellationToken ct)
    {
        if (kindsCache is { } cached)
        {
            return cached;
        }

        // ⚡ b32: читальний шлях — джерела з кешу за ревізією графа й відбитком шаблонів (панель проблем питає їх щоразу).
        var revision = (await graph.GetAsync(ct).ConfigureAwait(false)).Revision;
        var found = (await SourceLinks.LoadCachedAsync(db, revision, ct).ConfigureAwait(false))
            .Select(l => l.State)
            .ToHashSet();

        kindsCache = (found.Contains(DocumentSourceState.ApprovedOnly), found.Contains(DocumentSourceState.Any));
        return kindsCache.Value;
    }
    /// <summary>Вид проблеми місяця за станом споживача і джерела; <c>null</c> — проблеми немає.</summary>
    private static (string? Kind, string? Reason) Classify(
        bool approved, DateTime? approvedAt, bool sourceApproved, DateTime? sourceApprovedAt)
    {
        if (!approved)
        {
            return sourceApproved ? (null, null) : (ISourceIssueReader.SourceMonthNotApproved, null);
        }

        if (!sourceApproved)
        {
            return (ISourceIssueReader.SourceChangedAfterApproval, ReasonNotApproved);
        }

        return sourceApprovedAt > approvedAt
            ? (ISourceIssueReader.SourceChangedAfterApproval, ReasonReapproved)
            : (null, null);
    }

    /// <summary>
    /// Обраний документ-джерело року і його затверджені місяці з моментом; кеш на шаблон-джерело × рік × проєкт вибору.
    /// ✎ hse400-direct-ref P2: споживач лише прямого посилання — документ ЙОГО проєкту (<see cref="ConsumerBinding.SourceProjectId"/>).
    /// </summary>
    private async Task<SourceYear?> SourceYearAsync(ConsumerBinding binding, int year, CancellationToken ct)
    {
        if (years.TryGetValue((binding.Id, year, binding.SourceProjectId), out var cached))
        {
            return cached;
        }

        var store = new DocumentSourceStore(db, graph);
        var tableIds = await SourceLinks.TableIdsAsync(db, binding.Link.SourceTemplateId, ct).ConfigureAwait(false);
        var chosen = await store.ChosenSourceDocumentAsync(tableIds, year, ct, binding.SourceProjectId).ConfigureAwait(false);
        SourceYear? result = null;
        if (chosen is not null)
        {
            var times = await DocumentSourceGate
                .ApprovedMonthTimesAsync(db, [chosen.DocumentId], tableIds, ct).ConfigureAwait(false);
            var approved = new Dictionary<int, DateTime?>();
            foreach (var ((_, _, sourceYear, month), at) in times)
            {
                if (sourceYear != year)
                {
                    continue;
                }

                approved[month] = approved.TryGetValue(month, out var seen) && (at is null || (seen is { } s && s >= at))
                    ? seen
                    : at;
            }

            result = new SourceYear(chosen.DocumentId, approved, chosen.PeriodKind, [.. tableIds]);
        }

        years[(binding.Id, year, binding.SourceProjectId)] = result;
        return result;
    }

    /// <summary>Код проєкту й бізнес-ключ документа-джерела; кеш на документ.</summary>
    private async Task<(string ProjectCode, string DocumentKey)> SourceFactsAsync(long documentId, CancellationToken ct)
    {
        if (sources.TryGetValue(documentId, out var cached))
        {
            return cached;
        }

        var facts = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new { ProjectCode = p.Code, d.BusinessKey })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        // ✎ Огляд b11 №5 (LOW 1): джерело, яке читав прогін, могли видалити — рядок позначки без коду й ключа.
        var result = facts is null ? (string.Empty, string.Empty) : (facts.ProjectCode, facts.BusinessKey);
        sources[documentId] = result;
        return result;
    }

    private sealed record SourceYear(long DocumentId, Dictionary<int, DateTime?> Approved, PeriodKind PeriodKind, List<int> TableIds)
    {
        /// <summary>Колонки таблиць зв'язки — лише для <c>Any</c> (лінива: <c>ApprovedOnly</c> їх не читає).</summary>
        public List<int>? ColumnIds { get; set; }
    }
}

/// <summary>Проблема джерела з тим, що потрібно правилу узгодженості.</summary>
/// <param name="Row">Рядок для панелі.</param>
/// <param name="Reason">
/// Для <c>SourceChangedAfterApproval</c> — <see cref="DocumentSourceIssues.ReasonNotApproved"/> чи
/// <see cref="DocumentSourceIssues.ReasonReapproved"/>; інакше <c>null</c>.
/// </param>
/// <param name="StateId">Найменший id стану оригіналу аркуша споживача за період (сутність знахідки); <c>null</c> — станів немає.</param>
internal sealed record SourceIssueFinding(SourceIssueRow Row, string? Reason, long? StateId);

