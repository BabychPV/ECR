// src/Ecr.Application/Documents/Issues/SheetMonthState.cs
using System.Globalization;
using Ecr.Application.Documents.CalcStatus;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.Issues;

/// <summary>Свіжість результатів методологій аркуша/документа за місяць (P-1204-ISSUES-ONE-SOURCE).</summary>
public enum SheetMonthFreshness
{
    /// <summary>Актуального прогону з числами документа за місяць немає.</summary>
    NoRun = 0,

    /// <summary>Входи не змінювались після старту актуального прогону.</summary>
    Fresh = 1,

    /// <summary>Входи змінились після старту актуального прогону — числа застарілі.</summary>
    Stale = 2,
}

/// <summary>Вердикт одного місяця.</summary>
/// <param name="PeriodKey">Місяць.</param>
/// <param name="Freshness">Свіжість (єдине джерело — <see cref="SheetMonthState.FreshnessAsync"/>).</param>
/// <param name="CalculatedAt">Кінець актуального прогону; <c>null</c> — прогону немає.</param>
/// <param name="InputsChangedAt">Остання зміна входів після старту прогону; <c>null</c> — не змінювались.</param>
/// <param name="Recalculable">Застарілий місяць перерахунок перерахує (кнопка/авто); для свіжого — <c>false</c>.</param>
/// <param name="LockedReason">Чому застарілий місяць не перераховується (<see cref="CalcLockedReasons"/>); інакше <c>null</c>.</param>
public sealed record SheetMonthVerdict(
    int PeriodKey,
    SheetMonthFreshness Freshness,
    DateTime? CalculatedAt,
    DateTime? InputsChangedAt,
    bool Recalculable,
    string? LockedReason)
{
    /// <summary>Застаріло.</summary>
    public bool IsStale => Freshness == SheetMonthFreshness.Stale;
}

/// <summary>Збережена перевірка місяця як кеш: коли перевіряли і чи вона застаріла відносно живої свіжості.</summary>
/// <param name="ValidatedAt">Момент збереженої перевірки (<c>wf.ValidationResult.RunAt</c>).</param>
/// <param name="ChangedAt">
/// <c>max(InputsChangedAt, CalculatedAt)</c> живої свіжості; <c>null</c> — нема з чим порівнювати.
/// </param>
public sealed record ValidationCacheState(DateTime ValidatedAt, DateTime? ChangedAt)
{
    /// <summary>Перевірка старша за зміну входів чи прогін розрахунку — її знахідки застарілі (AC-2).</summary>
    public bool Outdated => ChangedAt is { } changed && ValidatedAt < changed;
}

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (квіз людини 04.12, «одна функція»): ЄДИНЕ джерело відповіді «чи свіжі результати методологій
/// місяця і що з цього бачать знахідки» для подання (<c>SubmitBlockChecks</c>), «Перевірити» (<c>ValidateDocumentHandler</c>),
/// збереженої перевірки (Issues, <c>GetValidationResultHandler</c>) і чипа/картки (<c>GetDocumentCalcStatusHandler</c>,
/// <c>GetDocumentHandler</c>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Доти кожен споживач відповідав по-своєму: подання — за <c>GetCalculationFreshnessAsync</c>, чип — за окремим запитом
/// застарілих місяців і з «закритий = не застарілий», Issues — за збереженим знімком перевірки, який ніхто не інвалідовував.
/// Live doc 96 202601: правка в закритому місяці після прогону — подання «застаріло», Issues — ні.
/// </para>
/// <para>
/// Правила: вердикт «застаріло» — ЛИШЕ зі свіжості (<see cref="FreshnessAsync"/>), стан періоду його не гасить (закритий місяць
/// зі свіжою правкою — застарілий, з причиною <c>closed</c>, якщо перерахувати не можна); «перерахується чи ні» —
/// <see cref="DocumentStaleMonths"/>. Збережена перевірка — кеш (<see cref="ValidationCache"/>, <see cref="Reconcile"/>):
/// знімок ніколи не перемагає живу свіжість.
/// </para>
/// <para>
/// ⚠ Сторож <c>SheetMonthStateSingleSourceTests</c> (Architecture): <c>IMethodologyStore.GetCalculationFreshness*</c>,
/// <c>IValidationResultStore.GetLatestAsync</c> і <c>DocumentStaleMonths.ClassifyAsync</c> кличе лише цей клас.
/// </para>
/// </remarks>
public sealed class SheetMonthState(IMethodologyStore methodologies, DocumentStaleMonths classifier)
{
    /// <summary>Ключ каталогу зауваження «перевірка застаріла» (Info).</summary>
    public const string OutdatedMessageKey = "issues.validationOutdated";

    /// <summary>Код правила зауваження «перевірка застаріла» (не код помилки каталогу).</summary>
    public const string OutdatedRuleCode = "ISSUES-OUTDATED";

    /// <summary>Свіжість результатів методологій місяця — ЄДИНЕ місце виклику сховища.</summary>
    /// <param name="store">Сховище методологій.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="tableDefIds">Таблиці, зміни яких рахуються (замикання аркуша); <c>null</c> — увесь документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public static Task<CalculationFreshness> FreshnessAsync(
        IMethodologyStore store, long documentId, int periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.GetCalculationFreshnessAsync(documentId, periodKey, tableDefIds, ct);
    }

    /// <summary>
    /// <see cref="FreshnessAsync"/> and <see cref="CalculationFreshness.OfSheet"/> for several sheets of the month, each with the tables its
    /// numbers depend on: one command, and one more when some sheet depends on the whole document.
    /// </summary>
    /// <param name="store">Methodologies.</param>
    /// <param name="ofMonth">The same month, asked with any tables.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="tablesOfSheets">Sheet and its tables; <c>null</c> - the whole document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<int, CalculationFreshness>> FreshnessOfSheetsAsync(
        IMethodologyStore store, CalculationFreshness ofMonth, long documentId, int periodKey,
        IReadOnlyDictionary<int, IReadOnlyCollection<int>?> tablesOfSheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(ofMonth);
        ArgumentNullException.ThrowIfNull(tablesOfSheets);
        var known = tablesOfSheets.Values.Where(t => t is not null).SelectMany(t => t!).Distinct().Order().ToList();

        // Since when: the oldest moment a sheet of the month was calculated at.
        var since = (ofMonth.Sheets?.Entries.Values.Select(m => m.At) ?? []).Append(ofMonth.RunStartedAt).Min();
        var last = known.Count == 0 || since is null
            ? new Dictionary<int, DateTime>()
            : await store.GetLastInputByTableAsync(documentId, periodKey, since.Value, known, ct).ConfigureAwait(false);
        var whole = tablesOfSheets.Values.Any(t => t is null)
            ? await FreshnessAsync(store, documentId, periodKey, null, ct).ConfigureAwait(false)
            : null;
        return tablesOfSheets.ToDictionary(s => s.Key, s => (s.Value is null ? whole! : Of(s.Value)).OfSheet(s.Key));

        CalculationFreshness Of(IReadOnlyCollection<int> tables)
        {
            var at = tables.Where(last.ContainsKey).Select(t => (DateTime?)last[t]).Max();
            return ofMonth with
            {
                LastInputAt = at,
                InputsChangedAt = ofMonth.CalculatedAt is not null && at > ofMonth.RunStartedAt ? at : null,
                ChangedRegistries = [],
            };
        }
    }

    /// <summary>Свіжість набору місяців — одним пакетом.</summary>
    /// <param name="store">Сховище методологій.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Місяці.</param>
    /// <param name="tableDefIds">Як у <see cref="FreshnessAsync"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    public static Task<IReadOnlyDictionary<int, CalculationFreshness>> FreshnessManyAsync(
        IMethodologyStore store, long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int>? tableDefIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.GetCalculationFreshnessManyAsync(documentId, periodKeys, tableDefIds, ct);
    }

    /// <summary>Whether no number of a template formula can be old in any of the months; <c>false</c> - they have to be asked.</summary>
    /// <param name="store">Methodologies.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task<bool> NoFormulaIsBehindAsync(
        IMethodologyStore store, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.NoFormulaIsBehindAsync(documentId, periodKeys, ct);
    }

    /// <summary>Остання збережена перевірка місяця — ЄДИНЕ місце читання сховища перевірок.</summary>
    /// <param name="results">Сховище перевірок.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="ct">Токен скасування.</param>
    public static Task<ValidationSummary?> LatestValidationAsync(
        IValidationResultStore results, long documentId, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(results);
        return results.GetLatestAsync(documentId, periodKey, ct);
    }

    /// <summary>Свіжість одним словом.</summary>
    /// <param name="freshness">Свіжість зі сховища.</param>
    public static SheetMonthFreshness Classify(CalculationFreshness freshness)
    {
        ArgumentNullException.ThrowIfNull(freshness);
        if (freshness.IsStale)
        {
            return SheetMonthFreshness.Stale;
        }

        return freshness.CalculatedAt is null ? SheetMonthFreshness.NoRun : SheetMonthFreshness.Fresh;
    }

    /// <summary>Вердикти місяців: свіжість і, для застарілих, чи перерахується.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Місяці.</param>
    /// <param name="tableDefIds">Таблиці (замикання аркуша); <c>null</c> — увесь документ.</param>
    /// <param name="bypassClosed">Читач обходить закриття (адміністратор усього, AC-45).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="viewer">Читач: закритий якір відкритого року «перерахується» лише тому, хто може правити аркуш (квіз 04.12).</param>
    /// <returns>Вердикти за зростанням місяця.</returns>
    public async Task<IReadOnlyList<SheetMonthVerdict>> GetAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<int>? tableDefIds, bool bypassClosed,
        CancellationToken ct, Security.AccessProfile? viewer = null)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Distinct().Order().ToList();
        var freshness = keys.Count == 1
            ? new Dictionary<int, CalculationFreshness>
            {
                [keys[0]] = await FreshnessAsync(methodologies, documentId, keys[0], tableDefIds, ct).ConfigureAwait(false),
            }
            : await FreshnessManyAsync(methodologies, documentId, keys, tableDefIds, ct).ConfigureAwait(false);

        var stale = keys
            .Where(k => freshness.TryGetValue(k, out var f) && f.IsStale)
            .Select(k => new StaleMonthFact(k, freshness[k].InputsChangedAt) { FormulasLost = freshness[k].LostFormulaTables.Count > 0 })
            .ToList();
        var reasons = (await classifier.ClassifyAsync(documentId, stale, bypassClosed, ct, viewer).ConfigureAwait(false))
            .ToDictionary(m => m.PeriodKey);

        return
        [
            .. keys.Select(k =>
            {
                var f = freshness.GetValueOrDefault(k) ?? new CalculationFreshness(null, null);
                var reason = reasons.GetValueOrDefault(k);
                return new SheetMonthVerdict(
                    k, Classify(f), f.CalculatedAt, f.InputsChangedAt, reason?.Recalculable == true, reason?.LockedReason);
            }),
        ];
    }

    /// <summary>
    /// Застарілі місяці документа для чипа й картки: місяць запиту, а в річній розкладці — усі місяці року. Застарілість — з
    /// <see cref="FreshnessAsync"/> по всьому документу; «перерахується» — <see cref="DocumentStaleMonths"/>.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць запиту.</param>
    /// <param name="year">Рік річної розкладки; <c>null</c> — лише місяць запиту.</param>
    /// <param name="bypassClosed">Читач обходить закриття (AC-45).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="viewer">Читач (як у <see cref="GetAsync"/>).</param>
    /// <param name="approvedReads">
    /// fx-approved-month-mark: months whose approved sheets read data changed after the approval. No run calculates them, so they are never
    /// "recalculable", also when another sheet of the month is still open.
    /// </param>
    public async Task<IReadOnlyList<CalcStaleMonthDto>> CalcStaleMonthsAsync(
        long documentId, int periodKey, int? year, bool bypassClosed, CancellationToken ct, Security.AccessProfile? viewer = null,
        IReadOnlyList<StaleMonthFact>? approvedReads = null)
    {
        int[] keys = year is { } y ? [.. Enumerable.Range(1, 12).Select(m => (y * 100) + m)] : [periodKey];
        var stale = (await GetAsync(documentId, keys, tableDefIds: null, bypassClosed, ct, viewer).ConfigureAwait(false))
            .Where(v => v.IsStale)
            .Select(v => new CalcStaleMonthDto(v.PeriodKey, v.InputsChangedAt, v.Recalculable, v.LockedReason))
            .ToList();
        var approved = (approvedReads ?? []).Where(m => keys.Contains(m.PeriodKey) && !stale.Exists(s => s.PeriodKey == m.PeriodKey)).ToList();
        if (approved.Count == 0)
        {
            return stale;
        }

        var shown = (await classifier.ClassifyAsync(documentId, approved, bypassClosed, ct, viewer).ConfigureAwait(false))
            .Select(m => m with { Recalculable = false, LockedReason = m.LockedReason ?? CalcLockedReasons.Approved });
        return [.. stale.Concat(shown).OrderBy(m => m.PeriodKey)];
    }

    /// <summary>Збережена перевірка проти живої свіжості місяця (AC-2).</summary>
    /// <param name="validatedAt">Момент збереженої перевірки.</param>
    /// <param name="live">Жива свіжість місяця (увесь документ).</param>
    public static ValidationCacheState ValidationCache(DateTime validatedAt, CalculationFreshness live)
    {
        ArgumentNullException.ThrowIfNull(live);
        DateTime? changed = (live.InputsChangedAt, live.CalculatedAt) switch
        {
            ({ } inputs, { } calculated) => inputs > calculated ? inputs : calculated,
            ({ } inputs, null) => inputs,
            (null, { } calculated) => calculated,
            _ => null,
        };
        return new ValidationCacheState(validatedAt, changed);
    }

    /// <summary>Зауваження «перевірка застаріла» (Info, рівня документа).</summary>
    /// <param name="cache">Стан кешу (<see cref="ValidationCacheState.Outdated"/>).</param>
    /// <param name="revealChangedAt">
    /// ✎ огляд MED-3 (b30): момент зміни входів — лише читачеві без схованого (він рахується по ВСЬОМУ документу); звуженому —
    /// без моменту.
    /// </param>
    public static ValidationMessage OutdatedNote(ValidationCacheState cache, bool revealChangedAt = true)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["validatedAt"] = Utc(cache.ValidatedAt).ToString("O", CultureInfo.InvariantCulture),
            ["changedAt"] = revealChangedAt && cache.ChangedAt is { } changed ? Utc(changed).ToString("O", CultureInfo.InvariantCulture) : string.Empty,
        };
        return new ValidationMessage(
            ValidationSeverity.Info,
            OutdatedRuleCode,
            "The data or calculation results changed after this check; the findings may be out of date.",
            TableDefId: 0,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: OutdatedMessageKey,
            Params: parameters);
    }

    /// <summary>Чи це зауваження «перевірка застаріла» (видиме кожному читачеві: нічого схованого не несе).</summary>
    /// <param name="message">Повідомлення.</param>
    public static bool IsOutdatedNote(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.TableDefId == 0 && message.RuleCode == OutdatedRuleCode && message.MessageKey == OutdatedMessageKey;
    }

    /// <summary>
    /// Збережені знахідки як кеш (AC-2): збережене «результати застаріли» (<c>ECR-SUB-4221</c>) замінюється ЖИВИМ
    /// (<paramref name="liveStale"/>), збережена позначка «застаріла» — свіжою, і якщо перевірка старша за зміну входів чи
    /// прогін — додається зауваження «перевірка застаріла».
    /// </summary>
    /// <param name="stored">Збережені знахідки.</param>
    /// <param name="liveStale">Живі «результати застаріли» (<see cref="LiveStaleMessagesAsync"/>).</param>
    /// <param name="cache">Стан кешу.</param>
    /// <param name="revealChangedAt">Чи показувати момент зміни входів (див. <see cref="OutdatedNote"/>).</param>
    /// <param name="liveGates">
    /// ✎ live b39 A: живі тимчасові ворота подання (<see cref="LiveGatesAsync"/>) — збережені (<see cref="TransientGateKeys"/>)
    /// замінюються ними; <c>null</c> — не рахували (збережені лишаються).
    /// </param>
    public static List<ValidationMessage> Reconcile(
        IEnumerable<ValidationMessage> stored, IEnumerable<ValidationMessage> liveStale, ValidationCacheState cache,
        bool revealChangedAt = true, IReadOnlyList<ValidationMessage>? liveGates = null)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(liveStale);
        ArgumentNullException.ThrowIfNull(cache);

        var result = stored
            .Where(m => !Workflow.SubmitBlockChecks.IsAboutFreshness(m.MessageKey) && !IsOutdatedNote(m)
                        && !(liveGates is not null && IsTransientGate(m)))
            .ToList();
        result.AddRange(liveStale);
        result.AddRange(liveGates ?? []);
        DropCoveredOverdueWarning(result);
        if (cache.Outdated)
        {
            result.Add(OutdatedNote(cache, revealChangedAt));
        }

        return result;
    }

    /// <summary>
    /// Живі «результати методологій застаріли» по аркушах документа — та сама перевірка, що зупиняє подання
    /// (<see cref="Workflow.SubmitBlockChecks.FindStaleMethodologyResultsAsync"/>), по одному зауваженню на аркуш.
    /// </summary>
    /// <remarks>
    /// ⛔ Застарілість — рівня АРКУША (дизайн §3): знахідка несе всі таблиці аркуша (<see cref="HiddenValidationIssues.FromSheetRefusal"/>),
    /// і читачеві її кріпить на першу ВИДИМУ таблицю <see cref="HiddenValidationIssues.ForViewer"/> — одна реалізація на всі поверхні.
    /// </remarks>
    /// <param name="deps">Залежності перевірки свіжості.</param>
    /// <param name="snapshot">Знімок версії.</param>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="presentTables">Таблиці з екземплярами в місяці (оригінали).</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="bindings">Bindings of these tables that the caller has read for several months; <c>null</c> - they are read here.</param>
    /// <param name="known">State of the months that the caller has read; <c>null</c> - it is read here.</param>
    /// <param name="readerCopy">A copy of the only sheet that is asked; <c>null</c> - the originals.</param>
    /// <param name="year">What the sheets are asked for in all months of the request; <c>null</c> - only this month is read.</param>
    public static async Task<IReadOnlyList<ValidationMessage>> LiveStaleMessagesAsync(
        StaleCheckDependencies deps,
        TemplateVersionSnapshot snapshot,
        int templateVersionId,
        IReadOnlySet<int> presentTables,
        long documentId,
        int periodKey,
        CancellationToken ct,
        ResultBindings? bindings = null,
        IReadOnlyDictionary<int, CalculationFreshness>? known = null,
        (int SheetDefId, long SheetCopyId)? readerCopy = null,
        SheetsOfYear? year = null)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(presentTables);

        // R4: an approved sheet is asked about the methodologies it was approved with, like its grid. One command for all sheets.
        // A copy asks as its submission does: the approval of the original says nothing about it.
        var ofMonth = readerCopy is not null
            ? null
            : bindings ?? await ResultBindings
                .ReadWithoutVersionsAsync(deps.Methodologies, documentId, [periodKey], [.. presentTables], ct)
                .ConfigureAwait(false);

        var names = deps.Names ?? new Workflow.PeriodNames(deps.Periods, documentId);
        var messages = new List<ValidationMessage>();
        var oldNumbers = new Workflow.OldNumbersRead(
            deps.Methodologies, deps.Versions, snapshot, templateVersionId, documentId, periodKey, deps.Periods,
            yearLayout: await YearDocumentPeriods.HoldsYearAsync(deps.MonthRouter, templateVersionId, documentId, periodKey, ct).ConfigureAwait(false),
            workflow: deps.Workflow, known: known,
            readerCopy: readerCopy);
        foreach (var sheet in snapshot.Sheets)
        {
            var tableIds = sheet.Tables.Where(t => !t.IsDeleted && presentTables.Contains(t.Id)).Select(t => t.Id).ToList();
            if (tableIds.Count == 0)
            {
                continue;
            }

            var bound = ofMonth is null
                ? await deps.Methodologies.GetMethodologyIdsBoundToTablesAsync(tableIds, ct).ConfigureAwait(false) ?? []
                : [.. tableIds.SelectMany(t => ofMonth.MethodologiesOf(periodKey, null, t)).Distinct().Order()];
            var stale = await Workflow.SubmitBlockChecks.FindStaleMethodologyResultsAsync(
                deps.Methodologies, deps.Versions, deps.ScriptRuntime, deps.Access, deps.Profile, snapshot, templateVersionId,
                tableIds, bound, documentId, periodKey, ct, oldNumbers, year, names, deps.Documents).ConfigureAwait(false);
            if (stale is null)
            {
                continue;
            }

            messages.Add(HiddenValidationIssues.FromSheetRefusal(stale, tableIds));
        }

        return messages;
    }

    /// <summary>
    /// The same for one month before anything is known of it: the sheets are asked in full only when the month may be out of date or
    /// one of them reads an old number of another month.
    /// </summary>
    /// <param name="deps">Dependencies of the check.</param>
    /// <param name="metadata">Structure of the version.</param>
    /// <param name="rows">Tables of the month.</param>
    /// <param name="onlyTables">Tables of the sheet that is asked; <c>null</c> - all sheets.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="key">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="readerCopy">A copy of the only sheet that is asked; <c>null</c> - the originals.</param>
    public static async Task<IReadOnlyList<ValidationMessage>> LiveStaleMessagesOfMonthAsync(
        StaleCheckDependencies deps, IMetadataCache metadata, IRowStore rows, IReadOnlySet<int>? onlyTables, long documentId, PeriodKey key,
        CancellationToken ct, (int SheetDefId, long SheetCopyId)? readerCopy = null)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(rows);

        var ofMonth = await FreshnessAsync(deps.Methodologies, documentId, key.Value, tableDefIds: null, ct).ConfigureAwait(false);
        var instances = (await rows.GetTableInstancesAsync(documentId, key, ct).ConfigureAwait(false))
            .Where(i => i.SheetCopyId is null && onlyTables?.Contains(i.TableDefId) != false)
            .ToList();
        if (instances.Count == 0)
        {
            return [];
        }

        var versionId = instances[0].TemplateVersionId;
        var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
        var tables = instances.Select(i => i.TableDefId).ToHashSet();
        return readerCopy is not null || ofMonth.MayHaveSheetBehind || await ReadsOldNumberAsync().ConfigureAwait(false)
            ? await LiveStaleMessagesAsync(deps, snapshot, versionId, tables, documentId, key.Value, ct, readerCopy: readerCopy).ConfigureAwait(false)
            : [];

        // The month itself may be up to date while a sheet reads an old number of another month: the submission is refused for that too.
        async Task<bool> ReadsOldNumberAsync()
        {
            var oldNumbers = new Workflow.OldNumbersRead(
                deps.Methodologies, deps.Versions, snapshot, versionId, documentId, key.Value, deps.Periods,
                yearLayout: await YearDocumentPeriods.HoldsYearAsync(deps.MonthRouter, versionId, documentId, key.Value, ct).ConfigureAwait(false),
                asked: ofMonth, workflow: deps.Workflow);
            foreach (var sheet in snapshot.Sheets.Where(s => s.Tables.Any(t => !t.IsDeleted && tables.Contains(t.Id))))
            {
                if ((await oldNumbers.MonthsBehindAsync(sheet.Id, ct).ConfigureAwait(false)).Count > 0)
                {
                    return true;
                }
            }

            return await MayReadOldResultsOfOtherMonthsAsync(deps.Versions, snapshot, versionId, tables, key.Value, oldNumbers, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F335: whether a rule or a comparison of the month reads the result of another month that may be out of date. One command, and only when there is
    /// such a rule. For a month that has nothing out of date itself: that answers for its other sheets too.
    /// </summary>
    /// <param name="versions">Relations of the version.</param>
    /// <param name="snapshot">Template version.</param>
    /// <param name="templateVersionId">Its id.</param>
    /// <param name="onlyTables">Tables that are asked; <c>null</c> - all.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="oldNumbers">State of the months.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<bool> MayReadOldResultsOfOtherMonthsAsync(
        ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId, IReadOnlySet<int>? onlyTables, int periodKey,
        Workflow.OldNumbersRead oldNumbers, CancellationToken ct)
    {
        if (!oldNumbers.KeepsResultsByMonth)
        {
            return false;
        }

        var elsewhere = new HashSet<int>();
        foreach (var sheet in snapshot.Sheets)
        {
            int[] ofSheet = [.. sheet.Tables.Where(t => !t.IsDeleted && onlyTables?.Contains(t.Id) != false).Select(t => t.Id)];
            elsewhere.UnionWith((await ResultsReadElsewhere
                    .FindAsync(versions, snapshot, templateVersionId, ofSheet, periodKey, byMonth: true, ct).ConfigureAwait(false))
                .Select(p => p.PeriodKey).Where(p => p != periodKey));
        }

        return elsewhere.Count > 0
            && (await oldNumbers.WholeAsync(elsewhere, ct).ConfigureAwait(false)).Values.Any(m => m.MayHaveSheetBehind);
    }

    /// <summary>
    /// ✎ live b39 A: ключі ТИМЧАСОВИХ воріт подання — стан, що минає сам (іде перерахунок документа чи каскад від джерела, місяць
    /// джерела ще не затверджено): у збереженій перевірці вони лише кеш і при читанні рахуються наново.
    /// </summary>
    public static readonly IReadOnlySet<string> TransientGateKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        Workflow.SourceCascadePendingCheck.MessageKey,
        Workflow.SourceCascadePendingCheck.OwnRecalculationMessageKey,
        Workflow.SourceCascadePendingCheck.NotQueuedMessageKey,
        Workflow.SourceCascadePendingCheck.OverdueMessageKey,
        Workflow.SourceCascadePendingCheck.ProjectPendingMessageKey,
        Workflow.SourceCascadePendingCheck.RegistryPendingMessageKey,
        Workflow.SourceCascadePendingCheck.SourceDataChangedMessageKey,
        Workflow.SourceMonthApprovalCheck.MessageKey,
        Workflow.SourceMonthApprovalCheck.HiddenMessageKey,
        Workflow.SourceMonthApprovalCheck.ProjectMissingMessageKey,
        Workflow.SourceCascadePendingCheck.PublishWaitingMessageKey,
        Workflow.SourceCascadePendingCheck.PublishFailingMessageKey,
        Workflow.SourceCascadePendingCheck.PublishFailingNoRightMessageKey,
        Workflow.SourceCascadePendingCheck.PublishFailingHiddenMessageKey,
        Workflow.SourceCascadePendingCheck.PublishSourceFailingMessageKey,
        Workflow.SourceCascadePendingCheck.PublishSourceFailingMonthsHiddenMessageKey,
        Workflow.SourceCascadePendingCheck.PublishSourceFailingHiddenMessageKey,
        Workflow.SourceCascadePendingCheck.PublishNotPreparedMessageKey,
        Workflow.SourceCascadePendingCheck.QueueFailingMessageKey,
        Workflow.SourceCascadePendingCheck.OpenedMonthFailingMessageKey,
        Workflow.SourceCascadePendingCheck.OpenedMonthFailingNoRightMessageKey,
        Workflow.SourceCascadePendingCheck.OpenedMonthFailingHiddenMessageKey,
        Workflow.SourceCascadePendingCheck.QueueSourceFailingMessageKey,
    };

    /// <summary>Чи це тимчасові ворота подання (<see cref="TransientGateKeys"/>).</summary>
    /// <param name="message">Повідомлення.</param>
    public static bool IsTransientGate(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.MessageKey is { } key && TransientGateKeys.Contains(key);
    }

    /// <summary>
    /// The transient gates that end by themselves in seconds or minutes (a recalculation or a source cascade is running): left out
    /// of the stored validation counts, because nothing recounts those when the job ends. The other <see cref="TransientGateKeys"/>
    /// (source month not approved, no source document) last until a person acts, often for weeks, so they are counted: otherwise the
    /// document list shows 0 errors while Issues shows one and submit refuses. A recalculation that cannot be started, and one
    /// that cannot be read, are counted too: that may last for hours.
    /// </summary>
    public static readonly IReadOnlySet<string> ShortLivedGateKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        Workflow.SourceCascadePendingCheck.MessageKey,
        Workflow.SourceCascadePendingCheck.OwnRecalculationMessageKey,
        Workflow.SourceCascadePendingCheck.NotQueuedMessageKey,
        Workflow.SourceCascadePendingCheck.ProjectPendingMessageKey,
        Workflow.SourceCascadePendingCheck.RegistryPendingMessageKey,
        Workflow.SourceCascadePendingCheck.PublishWaitingMessageKey,
    };

    /// <summary>Whether the message is a short-lived gate (<see cref="ShortLivedGateKeys"/>).</summary>
    /// <param name="message">The message.</param>
    public static bool IsShortLivedGate(ValidationMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.MessageKey is { } key && ShortLivedGateKeys.Contains(key);
    }

    /// <summary>
    /// Живі тимчасові ворота подання місяця — ті самі перевірки, що зупиняють «Подати» (<see cref="Workflow.SourceMonthApprovalCheck"/>,
    /// <see cref="Workflow.SourceCascadePendingCheck"/>), як знахідки рівня документа. <c>null</c> — жодних воріт не під'єднано.
    /// </summary>
    /// <param name="sourceMonthGate">Ворота місяця джерела.</param>
    /// <param name="cascadeGate">Ворота перерахунку/каскаду.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="mayRecalculate">Whether the reader may recalculate the whole document (the text of a publish that keeps failing).</param>
    /// <param name="maySeeSource">Whether the reader may open a source document (its id), for both checks; <c>null</c> - no, it is not named.</param>
    /// <param name="seesMonth">Whether the reader sees a month of a document (<see cref="NamedMonths.For"/>); <c>null</c> - no, no month is named.</param>
    /// <param name="names">Names of the periods; <c>null</c> - they are written as months.</param>
    public static async Task<IReadOnlyList<ValidationMessage>?> LiveGatesAsync(
        ISourceMonthApprovalGate? sourceMonthGate, ISourceCascadePendingGate? cascadeGate, long documentId, int periodKey,
        CancellationToken ct, Func<CancellationToken, Task<bool>>? mayRecalculate = null,
        Func<long, CancellationToken, Task<bool>>? maySeeSource = null, Func<long, int, CancellationToken, Task<bool>>? seesMonth = null,
        Workflow.PeriodNames? names = null)
    {
        if (sourceMonthGate is null && cascadeGate is null)
        {
            return null;
        }

        var gates = new List<ValidationMessage>();
        if (await Workflow.SourceMonthApprovalCheck.FindAsync(sourceMonthGate, documentId, periodKey, "Подання", ct, maySeeSource).ConfigureAwait(false)
            is { } sourceMonth)
        {
            gates.Add(HiddenValidationIssues.FromSubmitRefusal(sourceMonth));
        }

        var outdated = await Workflow.SourceCascadePendingCheck
            .IsOutdatedAsync(cascadeGate, documentId, periodKey, sheetDefId: null, sheetCopyId: null, ct).ConfigureAwait(false);
        if (await Workflow.SourceCascadePendingCheck.FindForSubmissionAsync(cascadeGate, documentId, periodKey, outdated, "Подання", ct, mayRecalculate, maySeeSource, seesMonth, names).ConfigureAwait(false)
            is { } cascade)
        {
            gates.Add(HiddenValidationIssues.FromSubmitRefusal(cascade));
        }
        else if (await Workflow.SourceCascadePendingCheck.FindOverdueAsync(cascadeGate, documentId, periodKey, ct).ConfigureAwait(false)
                 is { } overdue)
        {
            gates.Add(overdue);
        }

        return gates;
    }

    /// <summary>
    /// Leaves out the warning "the recalculation is not queued" where the refusal "the results are out of date" is already there: it
    /// says the same about the numbers and stops the submission.
    /// </summary>
    /// <param name="messages">Findings of one month.</param>
    public static void DropCoveredOverdueWarning(List<ValidationMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Exists(m => Workflow.SubmitBlockChecks.IsAboutFreshness(m.MessageKey)))
        {
            messages.RemoveAll(m => m.MessageKey == Workflow.SourceCascadePendingCheck.OverdueMessageKey);
        }
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}

/// <summary>Залежності перевірки застарілості аркуша (ті самі, що в подання).</summary>
/// <param name="Methodologies">Сховище методологій.</param>
/// <param name="Versions">Версії шаблонів (граф формул).</param>
/// <param name="ScriptRuntime">Скрипти методологій; <c>null</c> — без розширення області.</param>
/// <param name="Access">Рішення доступу.</param>
/// <param name="Profile">Профіль читача (видимість часу зміни входів).</param>
/// <param name="Periods">States of the other months a sheet reads; <c>null</c> - test factories.</param>
/// <param name="MonthRouter">Whether the version has a year layout; <c>null</c> - it has not (test factories).</param>
/// <param name="Workflow">When the sheets were submitted; <c>null</c> - test factories.</param>
/// <param name="Names">Names of the periods, one for all months of the request; <c>null</c> - made here from <paramref name="Periods"/>.</param>
/// <param name="Documents">Where the sheets of the document are read, for the months a finding may name; <c>null</c> - test factories.</param>
public sealed record StaleCheckDependencies(
    IMethodologyStore Methodologies,
    ITemplateVersionStore Versions,
    IScriptRuntimeStore? ScriptRuntime,
    Security.IAccessDecisionService Access,
    Security.AccessProfile Profile,
    IPeriodStore? Periods = null,
    IMonthColumnRouter? MonthRouter = null,
    IWorkflowStore? Workflow = null,
    Workflow.PeriodNames? Names = null,
    IDocumentStore? Documents = null);
