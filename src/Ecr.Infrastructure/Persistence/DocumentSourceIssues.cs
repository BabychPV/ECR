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
internal sealed partial class DocumentSourceIssues(EcrDbContext db, IDependencyGraphProvider graph)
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
    private readonly Dictionary<(long DocumentId, int PeriodKey, bool Legacy), string> now = [];
    private readonly Dictionary<(long DocumentId, int PeriodKey), IReadOnlyList<(int SheetDefId, long? CopyId)>> judged = [];
    private (bool ApprovedOnly, bool Any)? kindsCache;

    /// <summary>✎ F5-R (D-570): причина <c>SourceChangedAfterApproval</c> за <c>Any</c> — дані місяця джерела змінено після затвердження.</summary>
    public const string ReasonChanged = "changed";

    /// <summary>Reason of <c>SourceChangedAfterCalculation</c>: a draft month was calculated from source data that has changed since.</summary>
    public const string ReasonOutdatedDraft = "outdatedDraft";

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
    /// <param name="drafts">
    /// Only the months that are NOT approved, of links in the state <c>Any</c>: those calculated from source data that has changed
    /// since (<c>SourceChangedAfterCalculation</c>). <c>false</c> - everything else, as before.
    /// </param>
    /// <param name="sheet">With <paramref name="drafts"/>: judge only this sheet (the original or a copy); <c>null</c> - every one that is not approved.</param>
    /// <returns>За зростанням періоду й місяця; без повторів (кілька зв'язок одного місяця — один рядок).</returns>
    /// <remarks>
    /// ✎ F5-R (D-570, рішення людини P-1122-4): і зв'язки в стані <c>Any</c> — для ЗАТВЕРДЖЕНОГО періоду споживача, чиї дані
    /// місяця джерела змінено після затвердження (<see cref="SourceChangedAtAsync"/>): каскад затверджений аркуш не
    /// переписує (D-493/D-510), тож без позначки місяць мовчки лишався б зі старими числами. Жоден період не
    /// затверджено, а зв'язок <c>ApprovedOnly</c> немає — далі станів запитів немає.
    /// </remarks>
    public async Task<List<SourceIssueFinding>> ListAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct,
        IReadOnlyCollection<OwnTemplate>? owners = null, bool drafts = false,
        (int SheetDefId, long? CopyId)? sheet = null)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        if (periodKeys.Count == 0)
        {
            return [];
        }

        var kinds = await BindingKindsAsync(ct).ConfigureAwait(false);
        if (!kinds.Any && (drafts || !kinds.ApprovedOnly))
        {
            return [];
        }

        var keys = periodKeys.Distinct().Order().ToList();
        var states = await ApprovalsAsync(documentId, keys, ct).ConfigureAwait(false);

        bool Approved(int periodKey)
        {
            var own = states.Where(s => s.PeriodKey == periodKey).ToList();
            return own.Count > 0 && own.TrueForAll(s => s.Status == DocumentStatus.Approved);
        }

        if (drafts)
        {
            // A draft is compared with the source state its numbers were calculated from: it needs a run that recorded one.
            // A month with approved originals can still have copies that are drafts.
            var approvedKeys = keys.Where(Approved).ToList();
            if (approvedKeys.Count > 0)
            {
                var withCopies = preparedCopies is { } copies
                    ? [.. approvedKeys.Where(k => copies.Contains((documentId, k)))]
                    : await db.TableInstances.AsNoTracking()
                    .Where(i => i.DocumentId == documentId && approvedKeys.Contains(i.PeriodKeyValue) && i.SheetCopyId != null)
                    .Select(i => i.PeriodKeyValue)
                    .Distinct()
                    .ToListAsync(ct).ConfigureAwait(false);
                keys.RemoveAll(k => approvedKeys.Contains(k) && !withCopies.Contains(k));
            }

            await LoadRecordedAsync([.. keys.Select(k => (documentId, k))], ct).ConfigureAwait(false);
            keys.RemoveAll(k => seen[(documentId, k)].Known is null);
            if (keys.Count == 0)
            {
                return [];
            }
        }

        // ✎ F5-R: лише Any — потрібен хоч один затверджений період, інакше проблем Any бути не може.
        // One approved SHEET is enough: it keeps its numbers whatever the others do.
        else if (!kinds.ApprovedOnly && !states.Exists(s => s.Approved))
        {
            return [];
        }

        // ✎ B80 N5 (F13): зв'язки споживача для ВСІХ періодів — один прохід поза циклом (раніше 2 запити на період).
        var bindingsByPeriod = preparedBindings?.GetValueOrDefault(documentId) ?? await DocumentSourceMonthGate
            .ConsumerBindingsByPeriodAsync(db, graph, documentId, keys, ct, includeAny: kinds.Any, owners).ConfigureAwait(false);
        if (!drafts && preparedBindings?.ContainsKey(documentId) != true)
        {
            await ReadTogetherAsync(
                [.. bindingsByPeriod.Select(p => new JudgedMonth(documentId, p.Key, states.FindAll(s => s.PeriodKey == p.Key), p.Value))], ct)
                .ConfigureAwait(false);
        }

        var findings = new List<SourceIssueFinding>();
        foreach (var periodKey in keys)
        {
            if (!bindingsByPeriod.TryGetValue(periodKey, out var bindings) || bindings.Count == 0)
            {
                continue;
            }

            var own = states.Where(s => s.PeriodKey == periodKey).ToList();
            var approved = Approved(periodKey);
            var monthApprovedAt = approved && !drafts ? own.Min(s => s.ApprovedAt) : null;
            var sheetsApprovedAt = drafts ? null : EarliestApproval(own);
            var stateId = own.Count == 0 ? (long?)null : own.Min(s => s.Id);
            var year = periodKey / 100;

            foreach (var binding in bindings)
            {
                var approvedAt = binding.State == DocumentSourceState.Any ? sheetsApprovedAt : monthApprovedAt;
                if (binding.State == DocumentSourceState.Any ? !drafts && approvedAt is null : drafts)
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
                    if (!drafts && binding.State == DocumentSourceState.Any
                        && await VanishedSourceAsync(binding.Link.StatePrefix, year, documentId, periodKey, ct).ConfigureAwait(false) is { } vanished
                        && StaleOf(
                            approved ? own : await ReadingSheetsAsync(binding.Link.SourceTemplateId, documentId, periodKey, own, ct).ConfigureAwait(false),
                            approved) is { } older)
                    {
                        var gone = vanished > 0 ? await SourceFactsAsync(vanished, ct).ConfigureAwait(false) : (ProjectCode: string.Empty, DocumentKey: string.Empty);
                        findings.AddRange(DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100).Select(month =>
                            new SourceIssueFinding(
                                new SourceIssueRow(
                                    ISourceIssueReader.SourceChangedAfterApproval, periodKey, month, (year * 100) + month, vanished,
                                    gone.ProjectCode, gone.DocumentKey, null, older.ApprovedAt, null) { DataChanged = true },
                                ReasonChanged,
                                stateId) { SheetDefIds = older.SheetDefIds }));
                    }

                    continue;
                }

                foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100))
                {
                    string? kind;
                    string? reason;
                    DateTime? sourceApprovedAt = null;
                    DateTime? changedAt = null;
                    StaleApproval? stale = null;
                    if (drafts)
                    {
                        (kind, reason) = await DraftOutdatedAsync(
                                binding.Link.StatePrefix, source, year, month, documentId, periodKey, keys, sheet, ct).ConfigureAwait(false)
                            ? (ISourceIssueReader.SourceChangedAfterCalculation, ReasonOutdatedDraft)
                            : (null, null);
                    }
                    else if (binding.State == DocumentSourceState.Any)
                    {
                        // ✎ W15z M7 (огляд b11-2, b11 №3): правка, яку вже містять числа періоду споживача (Id не вищий за
                        // межу входів чинного прогону документа — InputsCellChangeWatermark), — не «змінено після». Доти
                        // повторне затвердження протягом 5 хв після правки джерела (повернути → F9 → подати → затвердити)
                        // лишалося позначеним назавжди. Межа — без годинників: Id закоміченого журналу, а не ChangedAt (мітка
                        // початку транзакції правки, годинник Api) проти StartedAt (годинник воркера); прогін, що не
                        // перерахував затверджене (перенесення, пропуск), межі не піднімає — і копії аркушів теж.
                        // ✎ P-1123-20: зміни джерела БЕЗ aud.CellChange (видалення рядка подією чи людиною, новий актуальний
                        // прогін джерела з іншими F_<X>) — стан джерела зараз ≠ стану, який бачив чинний прогін споживача.
                        // ✎ Огляд b11 №5 (HIGH): стан «невідомо» (збій знімка, без графа, чинний прогін усього проєкту) — змінено;
                        // стан прогону до міграції (NULL) — за рішенням людини P-1123-21 (LegacyStateMeansChanged).
                        (var changed, changedAt) = await ChangeSinceApprovalAsync(
                            binding, source, year, month, approvedAt!.Value, documentId, periodKey, ct).ConfigureAwait(false);
                        stale = changed
                            ? await StaleApprovalAsync(
                                binding.Link, source, year, month, documentId, periodKey, own, changedAt, ct).ConfigureAwait(false)
                            : null;
                        (kind, reason) = stale is null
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
                            facts.DocumentKey, sourceApprovedAt, stale?.ApprovedAt ?? approvedAt, changedAt) { DataChanged = reason == ReasonChanged },
                        reason,
                        stateId) { SheetDefIds = stale?.SheetDefIds });
                }
            }
        }

        return [.. findings.GroupBy(f => (f.Row.Kind, f.Row.PeriodKey, f.Row.MonthNumber)).Select(OneRow)];
    }

    /// <summary>
    /// ✎ P-1123-20: стан джерел документа-споживача <paramref name="documentId"/> за роки <paramref name="years"/> — те, що
    /// записує прогін споживача на старті (<c>CalculationRun.SourceStateJson</c>): для кожної зв'язки <c>Any</c> з читанням із
    /// document - the chosen source document of the year and the fingerprint of each of its owner periods of the month (<see cref="CurrentStatesAsync"/>).
    /// </summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="years">Роки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="legacy">v1 fingerprint - only for comparison with a v1 record (year-press detector, see <see cref="ResultsMarkerV2"/>).</param>
    /// <returns>JSON <c>{"{зв'язка}:{документ}:{період}": "{відбиток}"}</c> (порожній об'єкт — джерел немає).</returns>
    /// <remarks>
    /// ⛔ Що читає споживач (<see cref="SourceDocumentCompositionReader"/>): лише екземпляри ОРИГІНАЛУ таблиць зв'язки обраного
    /// документа (<c>SheetCopyId = NULL</c>) — комірки рядків і розрахункові <c>F_&lt;X&gt;</c> актуальних прогонів; ні
    /// копій аркушів, ні полів шапки (інших відображень зв'язки, ніж склад HSE400, немає — <c>MappingKind</c>). Тому
    /// додавання/видалення копії й шапка в стан не входять — числа споживача від них не залежать.
    /// </remarks>
    internal async Task<string> SourceStatesJsonAsync(
        long documentId, IReadOnlyCollection<int> years, CancellationToken ct, bool legacy = false)
    {
        var states = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var periodKeys = years.SelectMany(y => Enumerable.Range(1, 12).Select(m => (y * 100) + m)).ToList();
        var kinds = await BindingKindsAsync(ct).ConfigureAwait(false);
        if (kinds.Any && periodKeys.Count > 0)
        {
            var bindingsByPeriod = await DocumentSourceMonthGate
                .ConsumerBindingsByPeriodAsync(db, graph, documentId, periodKeys, ct, includeAny: true).ConfigureAwait(false);
            // ✎ Review L #1353 (MED 1): all press links go through one set of queries (chosen documents, tokens, fingerprints),
            // not one query per link: the number of DB calls does not grow with the number of links.
            var keys = bindingsByPeriod
                .SelectMany(p => p.Value
                    .Where(b => b.State == DocumentSourceState.Any)
                    .Select(b => (Prefix: b.Link.StatePrefix, Key: (Template: b.Link.SourceTemplateId, Year: p.Key / 100, Project: b.SourceProjectId))))
                .Distinct()
                .ToList();
            var chosen = await ResolveSourcesAsync([.. keys.Select(k => k.Key).Distinct()], ct).ConfigureAwait(false);
            var wanted = new List<(string Prefix, StateSource Source)>();
            foreach (var (prefix, key) in keys)
            {
                if (chosen.TryGetValue(key, out var source))
                {
                    var owners = Enumerable.Range(1, 12).Select(m => OwnerPeriod(source.Kind, key.Year, m)).Distinct().ToList();
                    wanted.Add((prefix, new StateSource(source.DocumentId, source.Tables, owners)));
                }
            }

            var current = await CurrentStatesAsync([.. wanted.Select(w => w.Source)], legacy, ct).ConfigureAwait(false);
            foreach (var (prefix, source) in wanted)
            {
                foreach (var owner in source.Periods)
                {
                    if (current.TryGetValue((source.DocumentId, owner), out var state))
                    {
                        states[StateKey(prefix, source.DocumentId, owner)] = state;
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

        await LoadRecordedAsync([(consumerId, consumerPeriod)], ct).ConfigureAwait(false);
        return seen[(consumerId, consumerPeriod)];
    }

    /// <summary>A current run of a month: of a document, or of a whole project (<c>Consumer = NULL</c>; its state is not asked for).</summary>
    private sealed record RecordedRun(long? Consumer, int ProjectId, int Period, long Id, string? SourceStateJson);

    /// <summary>The recorded states of consumer months, of one document or of many, in one query.</summary>
    /// <remarks>
    /// The runs are found by the whole key of their index: the document's own for each asked month, the one of the whole project once
    /// per project and month. Asked with OR, the runs of all documents of the project in that month are walked for every asked document.
    /// </remarks>
    private async Task LoadRecordedAsync(IReadOnlyCollection<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        var missing = months.Where(m => !seen.ContainsKey(m)).Distinct().ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var asked = PeriodsByDocument(missing);
        var rows = await db.Database.SqlQuery<RecordedRun>($"""
                WITH a AS (SELECT j.D, d.ProjectId, j.Periods
                             FROM OPENJSON({asked}) WITH (D bigint '$.d', Periods nvarchar(max) '$.p' AS JSON) AS j
                            INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = j.D)
                SELECT a.D AS Consumer, a.ProjectId, own.PeriodKey AS Period, own.Id, own.SourceStateJson
                  FROM a
                 CROSS APPLY OPENJSON(a.Periods) AS p
                 CROSS APPLY (SELECT r.PeriodKey, r.Id, r.SourceStateJson
                                FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.Status = N'Current' AND r.ProjectId = a.ProjectId AND r.PeriodKey = CAST(p.[value] AS int)
                                 AND r.DocumentId = a.D) AS own
                UNION ALL
                SELECT CAST(NULL AS bigint), m.ProjectId, whole.PeriodKey, whole.Id, CAST(NULL AS nvarchar(max))
                  FROM (SELECT DISTINCT a.ProjectId, CAST(p.[value] AS int) AS PeriodKey FROM a CROSS APPLY OPENJSON(a.Periods) AS p) AS m
                 CROSS APPLY (SELECT r.PeriodKey, r.Id
                                FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.Status = N'Current' AND r.ProjectId = m.ProjectId AND r.PeriodKey = m.PeriodKey
                                 AND r.DocumentId IS NULL) AS whole
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        var ofProjects = rows.Where(r => r.Consumer is null).ToLookup(r => (r.ProjectId, r.Period), r => r.Id);
        var ofDocuments = rows.Where(r => r.Consumer is not null).ToLookup(r => (r.Consumer!.Value, r.Period));
        foreach (var month in missing)
        {
            var own = ofDocuments[(month.DocumentId, month.PeriodKey)].MaxBy(r => r.Id);
            RecordedState result;
            if (own is null || ofProjects[(own.ProjectId, own.Period)].Any(id => id > own.Id))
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

            seen[month] = result;
        }
    }

    /// <summary>Months as <c>[{"d":document,"p":[periods]}]</c>: a document is then looked up once, whatever the number of its months.</summary>
    private static string PeriodsByDocument(IEnumerable<(long DocumentId, int PeriodKey)> months)
        => System.Text.Json.JsonSerializer.Serialize(months.GroupBy(m => m.DocumentId, m => m.PeriodKey).Select(g => new { d = g.Key, p = g.Distinct() }));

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

        return !recorded.Known.TryGetValue(StateKey(sourceKey, source.DocumentId, OwnerPeriod(source.PeriodKind, year, month)), out var was)
               || await DiffersFromNowAsync(was, source, year, month, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a draft month holds numbers from older source data. A run that calculated only a part of the month (one sheet; all but
    /// the approved ones) leaves the state of the month as it was and records its own per sheet (<see cref="WithSheets"/>): a sheet is
    /// up to date when either of the two is.
    /// </summary>
    /// <param name="sourceKey">Prefix of the source.</param>
    /// <param name="source">Chosen source document.</param>
    /// <param name="year">Year.</param>
    /// <param name="month">Month of the source.</param>
    /// <param name="consumerId">Consumer document.</param>
    /// <param name="consumerPeriod">Period of the consumer.</param>
    /// <param name="consumerPeriods">All periods asked about: their sheets are read together.</param>
    /// <param name="sheet">The sheet asked about; <c>null</c> - any that is not approved.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<bool> DraftOutdatedAsync(
        string sourceKey, SourceYear source, int year, int month, long consumerId, int consumerPeriod,
        IReadOnlyCollection<int> consumerPeriods, (int SheetDefId, long? CopyId)? sheet, CancellationToken ct)
    {
        if (!await SourceStateChangedAsync(sourceKey, source, year, month, consumerId, consumerPeriod, ct).ConfigureAwait(false))
        {
            return false;
        }

        var recorded = (await RecordedAsync(consumerId, consumerPeriod, ct).ConfigureAwait(false)).Known!;
        var key = StateKey(sourceKey, source.DocumentId, OwnerPeriod(source.PeriodKind, year, month));
        if (!judged.ContainsKey((consumerId, consumerPeriod)))
        {
            await LoadJudgedSheetsAsync(preparedDrafts ?? [.. consumerPeriods.Select(p => (consumerId, p))], ct).ConfigureAwait(false);
        }

        foreach (var each in judged[(consumerId, consumerPeriod)])
        {
            if ((sheet is null || each == sheet)
                && (!recorded.TryGetValue(SheetPrefix(each) + key, out var was)
                    || await DiffersFromNowAsync(was, source, year, month, ct).ConfigureAwait(false)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The sheets of consumer months (of one document or of many) that are not approved - originals and copies, each by its own state -
    /// and whose numbers can
    /// come from a source: a sheet with calculation results or with a formula that reads a source document; none of the two (nothing
    /// tells) - all of them. The same three queries for any number of months. Beside them what tells which source the approved originals
    /// read (<see cref="readers"/>).
    /// </summary>
    /// <remarks>
    /// Whether a table has results is asked with EXISTS by the whole key of the index of results, which holds the kind before the table:
    /// so the kinds are named. A run has thousands of results, and a list asks about many runs.
    /// </remarks>
    private async Task LoadJudgedSheetsAsync(IReadOnlyCollection<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        var documentIds = months.Select(m => m.DocumentId).Distinct().ToList();
        var periods = months.Select(m => m.PeriodKey).Distinct().ToList();
        var all = await (
                from i in db.TableInstances.AsNoTracking()
                where documentIds.Contains(i.DocumentId) && periods.Contains(i.PeriodKeyValue)
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                select new { i.DocumentId, Period = i.PeriodKeyValue, t.SheetDefId, i.SheetCopyId,
                    Approved = db.ApprovalStates.Any(a => a.DocumentId == i.DocumentId && a.PeriodKey == i.PeriodKeyValue
                                                          && a.SheetDefId == t.SheetDefId && a.SheetCopyId == i.SheetCopyId
                                                          && a.Status == DocumentStatus.Approved) })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var open = all.Where(o => !o.Approved).ToList();
        var asked = PeriodsByDocument(months);
        var kinds = System.Text.Json.JsonSerializer.Serialize(Enum.GetValues<CalculationResultKind>().Select(k => (int)k));
        var withResults = await db.Database.SqlQuery<SheetWithResults>($"""
                SELECT DISTINCT i.DocumentId, i.PeriodKey AS Period, t.SheetDefId
                  FROM OPENJSON({asked}) WITH (D bigint '$.d', Periods nvarchar(max) '$.p' AS JSON) AS a
                 INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = a.D
                 CROSS APPLY OPENJSON(a.Periods) AS p
                 CROSS APPLY (SELECT r.Id, r.PeriodKey
                                FROM calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE r.Status = N'Current' AND r.ProjectId = d.ProjectId AND r.PeriodKey = CAST(p.[value] AS int)
                                 AND r.DocumentId = a.D) AS run
                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                    ON i.PeriodKey = run.PeriodKey AND i.DocumentId = a.D
                 INNER JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                 WHERE EXISTS (SELECT 1
                                 FROM OPENJSON({kinds}) WITH (Kind tinyint '$') AS k
                                CROSS APPLY (SELECT TOP (1) x.Id
                                               FROM calc.CalculationResult AS x WITH (FORCESEEK (IX_CalculationResult_DocRun
                                                    (PeriodKey, DocumentId, CalculationRunId, Kind, TableInstanceId)))
                                              WHERE x.PeriodKey = i.PeriodKey AND x.DocumentId = i.DocumentId AND x.CalculationRunId = run.Id
                                                AND x.Kind = k.Kind AND x.TableInstanceId = i.Id) AS one)
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        var sheetIds = all.Select(o => o.SheetDefId).Distinct().ToList();
        var formulas = await (
                from t in db.TableDefs.AsNoTracking()
                where sheetIds.Contains(t.SheetDefId)
                join f in db.FormulaDefs.AsNoTracking() on t.Id equals f.TableDefId
                where !f.IsDeleted
                from d in db.FormulaDependencies.AsNoTracking()
                where d.FormulaDefId == f.Id && d.SourceTemplateId != null
                select new { t.SheetDefId, SourceTemplateId = d.SourceTemplateId!.Value })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var reads = formulas.ToLookup(f => f.SheetDefId, f => f.SourceTemplateId);

        foreach (var month in months.Distinct())
        {
            var sheets = open.Where(o => o.DocumentId == month.DocumentId && o.Period == month.PeriodKey)
                .Select(o => (o.SheetDefId, CopyId: o.SheetCopyId)).ToList();
            var results = withResults.Where(r => r.DocumentId == month.DocumentId && r.Period == month.PeriodKey).Select(r => r.SheetDefId).ToHashSet();
            var reading = sheets.FindAll(s => results.Contains(s.SheetDefId) || reads.Contains(s.SheetDefId));
            judged[month] = results.Count > 0 || reading.Count > 0 ? reading : sheets;

            readers[month] = new SourceReaders(
                all.Where(o => o.DocumentId == month.DocumentId && o.Period == month.PeriodKey && o.SheetCopyId == null).Select(o => o.SheetDefId).ToHashSet(),
                results, reads);
        }
    }

    /// <summary>A sheet of a month with at least one result of the current run of its document.</summary>
    private sealed record SheetWithResults(long DocumentId, int Period, int SheetDefId);

    private static string SheetPrefix((int SheetDefId, long? CopyId) sheet)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"s{sheet.SheetDefId}{(sheet.CopyId is { } copy ? $"c{copy}" : string.Empty)}/");

    /// <summary>
    /// The state a partial run records: the one of the month before it (<paramref name="previous"/>; its other numbers come from
    /// there) and, for each sheet the run calculated, the fingerprints that are different now. Keys of the month stay as they were,
    /// so readers of the month's state do not see the entries of the sheets.
    /// </summary>
    /// <param name="previous">State of the previous current run; <c>null</c> or unknown stays as it is.</param>
    /// <param name="current">State the run has seen.</param>
    /// <param name="sheets">Sheets it calculated: originals and copies.</param>
    internal static string? WithSheets(string? previous, string? current, IReadOnlyCollection<(int SheetDefId, long? CopyId)> sheets)
    {
        if (sheets.Count == 0 || Jobs.SeenSourceStates.Parse(previous) is not { } before || Jobs.SeenSourceStates.Parse(current) is not { } now)
        {
            return previous;
        }

        var prefixes = sheets.Select(SheetPrefix).ToList();
        var states = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in before.Where(p => !prefixes.Exists(x => p.Key.StartsWith(x, StringComparison.Ordinal))))
        {
            states[key] = value;
        }

        foreach (var (key, value) in now.Where(p => !before.TryGetValue(p.Key, out var was) || !string.Equals(was, p.Value, StringComparison.Ordinal)))
        {
            foreach (var prefix in prefixes)
            {
                states[prefix + key] = value;
            }
        }

        return System.Text.Json.JsonSerializer.Serialize(states);
    }

    /// <summary>Whether a recorded fingerprint of a month of the source is not the one it has now.</summary>
    private async Task<bool> DiffersFromNowAsync(string was, SourceYear source, int year, int month, CancellationToken ct)
    {
        var owner = OwnerPeriod(source.PeriodKind, year, month);

        // ✎ Review b11 no.5 (LOW 2): all owner periods of a source for the year - one query per source document. ✎ Review L #1353:
        // "now" in the record's format (v1 records remain in approved periods; only identical formats are compared).
        var legacy = !IsV2(was);
        if (!now.TryGetValue((source.DocumentId, owner, legacy), out var current))
        {
            var owners = Enumerable.Range(1, 12).Select(m => OwnerPeriod(source.PeriodKind, year, m)).Distinct().ToList();
            var states = await CurrentStatesAsync([new StateSource(source.DocumentId, source.TableIds, owners)], legacy, ct)
                .ConfigureAwait(false);
            foreach (var each in owners)
            {
                now[(source.DocumentId, each, legacy)] = states.GetValueOrDefault((source.DocumentId, each)) ?? string.Empty;
            }

            current = now[(source.DocumentId, owner, legacy)];
        }

        return !SameState(was, current);
    }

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
        var key = (source.DocumentId, OwnerPeriod(source.PeriodKind, year, month), approvedAt - ApprovalRaceMargin, consumerId, consumerPeriod);
        if (!changes.ContainsKey(key))
        {
            await LoadChangesAsync(new() { [key] = source }, ct).ConfigureAwait(false);
        }

        return changes[key];
    }

    /// <summary>Період-власник місяця за періодичністю проєкту (те саме правило, що <see cref="DocumentSourceGate.OwnedMonths"/>).</summary>
    internal static int OwnerPeriod(PeriodKind kind, int year, int month) => (year * 100) + kind switch
    {
        PeriodKind.Yearly => 1,
        PeriodKind.Quarterly => ((month - 1) / 3) + 1,
        _ => month,
    };

    /// <summary>
    /// F231: whether the run recorded the quarters of the source before the update, under the numbers 01, 04, 07 and 10, and so has nothing for
    /// the quarter of <paramref name="month"/>. No quarter has the number 07, so it tells the two apart. The first and the fourth
    /// quarter have their own state in such a record.
    /// </summary>
    /// <param name="known">Recorded states.</param>
    /// <param name="sourceKey">Prefix of the source.</param>
    /// <param name="source">Chosen source document.</param>
    /// <param name="year">Year.</param>
    /// <param name="month">Month of the source.</param>
    private static bool RecordedWithoutQuarter(
        Dictionary<string, string>? known, string sourceKey, SourceYear source, int year, int month)
        => source.PeriodKind == PeriodKind.Quarterly && known is not null
           && known.ContainsKey(StateKey(sourceKey, source.DocumentId, (year * 100) + 7))
           && !known.ContainsKey(StateKey(sourceKey, source.DocumentId, OwnerPeriod(source.PeriodKind, year, month)));

    /// <summary>
    /// The state of a run that recorded the quarters under the old numbers (<see cref="RecordedWithoutQuarter"/>), with the second and the third
    /// quarter as they are now: for a period nothing has changed for since that run. All else stays as recorded.
    /// </summary>
    /// <param name="recorded">State of the run.</param>
    /// <param name="current">State now.</param>
    /// <param name="sheets">
    /// The sheets it is recorded for, originals and copies, as in <see cref="WithSheets"/>: the quarters of the month stay as they were, and so does what
    /// a sheet has recorded already. <c>null</c> - for the whole month.
    /// </param>
    /// <returns><c>null</c> - there is nothing to record.</returns>
    internal static string? WithQuarters(string? recorded, string current, IReadOnlyCollection<(int SheetDefId, long? CopyId)>? sheets = null)
    {
        if (Jobs.SeenSourceStates.Parse(recorded) is not { } before || Jobs.SeenSourceStates.Parse(current) is not { } now)
        {
            return null;
        }

        // The key ends with the period: here it is cut after the year. A source of months has the number 07 now as well.
        var years = now.Keys
            .Where(k => k.EndsWith("02", StringComparison.Ordinal))
            .Select(k => k[..^2])
            .Where(y => before.ContainsKey(y + "07") && !before.ContainsKey(y + "02") && !now.ContainsKey(y + "07"))
            .ToList();
        if (years.Count == 0)
        {
            return null;
        }

        var states = new SortedDictionary<string, string>(before.ToDictionary(), StringComparer.Ordinal);
        if (sheets is not null)
        {
            var known = states.Count;
            foreach (var quarter in years.SelectMany(y => new[] { y + "02", y + "03" }).Where(now.ContainsKey))
            {
                foreach (var sheet in sheets)
                {
                    states.TryAdd(SheetPrefix(sheet) + quarter, now[quarter]);
                }
            }

            return states.Count == known ? null : System.Text.Json.JsonSerializer.Serialize(states);
        }

        foreach (var year in years)
        {
            states.Remove(year + "07");
            states.Remove(year + "10");
            states[year + "02"] = now[year + "02"];
            if (now.TryGetValue(year + "03", out var third))
            {
                states[year + "03"] = third;
            }
        }

        return System.Text.Json.JsonSerializer.Serialize(states);
    }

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
internal sealed record SourceIssueFinding(SourceIssueRow Row, string? Reason, long? StateId)
{
    /// <summary>The approved sheets that hold the older numbers; <c>null</c> - the row is about the month as a whole.</summary>
    public IReadOnlyList<int>? SheetDefIds { get; init; }

    /// <summary>The findings of several sources this one was joined from; <c>null</c> - there is one source.</summary>
    public IReadOnlyList<SourceIssueFinding>? PerSource { get; init; }
}

