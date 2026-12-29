using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// Останній збережений результат перевірки документа за період (ФВ-5.19).
/// </summary>
/// <remarks>
/// ⛔ Читання додане `W8` (директива №09 п.3, `S-19`). Підсумок ЗБЕРІГАВСЯ
/// давно — <c>ValidateDocumentHandler</c> кладе його в <c>wf.ValidationResult</c>
/// саме тому, що подання не має перевалідовувати документ, — але прочитати
/// його не міг ніхто: <c>IValidationResultStore.GetLatestAsync</c> не мав
/// жодного виклику у всій системі.
///
/// ⚠ Ціна відсутності видна на екрані: перелік зауважень жив рівно до
/// перезавантаження сторінки, і щоб побачити його знову, оператор мусив
/// ЗАПУСТИТИ перевірку заново — на великому документі це три секунди й
/// повний перерахунок правил заради списку, який уже було пораховано.
///
/// ⛔ B-11 (follow-up): <c>MessagesJson</c> зберігає <c>Message</c> уже
/// ВІДРЕНДЕРЕНИМ мовою того, хто ЗАПУСТИВ перевірку
/// (<c>ValidateDocumentHandler</c> → <c>TableValidation.Run(..., currentUser.Language)</c>
/// автора запуску). Читач з іншою мовою інтерфейсу бачив би чужий текст.
/// Тому тут кожне повідомлення ПЕРЕРЕЗОЛВЛЮЄТЬСЯ мовою ПОТОЧНОГО читача за
/// збереженими <c>RuleCode</c>+<c>TableDefId</c> проти живого знімка версії
/// шаблону (той самий снепшот, що вже читає <c>ValidateDocumentHandler</c>
/// через <see cref="IMetadataCache"/>) — формула ідентична
/// <c>ValidationEngine.ValidateScope</c>: <c>rule.MessageL10n.Get(language)
/// ?? rule.Code</c>. Правило, якого в поточному знімку вже немає (видалили
/// чи перейменували з часу останньої перевірки) — лишає збережений текст:
/// застаріле речення краще порожнього чи винятку.
///
/// ⛔ T2-07 / T3-03 / T4-06: повідомлення двигуна (Check, структурні, зламане
/// правило) не мають правила в знімку, тож їхній текст раніше лишався мовою
/// автора запуску. Тепер вони зберігають <c>MessageKey</c> + <c>Params</c>, і
/// текст збирається тут із каталогу <c>sys_ecr.UiString</c> мовою читача
/// (<see cref="ValidationMessageTemplates.Localize"/>) — ПІСЛЯ маскування
/// прихованого: значення джерела Check (лише в <c>Params</c>) недоступному
/// читачеві не доходять. Старий результат без ключа лишається текстом як є.
/// </remarks>
public sealed class GetValidationResultHandler(
    IValidationResultStore results,
    IDocumentStore documents,
    IMetadataCache metadata,
    Security.IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    ITemplateVersionStore templateVersions,
    IUiStringCatalog uiStrings,
    IMonthColumnRouter? monthRouter = null,

    // ✎ validation-after-recalc: збережене «результати застаріли» знімається, коли ТА САМА перевірка свіжості, що й у поданні
    // (`SubmitBlockChecks.FindStaleMethodologyResultsAsync`), каже «свіжо». `null` (тестові фабрики) — зауваження лишається як є.
    IMethodologyStore? methodologies = null,
    IScriptRuntimeStore? scriptRuntime = null,
    IRowStore? rowStore = null,

    // ✎ P-1204-ISSUES-ONE-SOURCE (live b39 A): тимчасові ворота подання (іде перерахунок/каскад, місяць джерела) — живі при читанні.
    ISourceMonthApprovalGate? sourceMonthGate = null,
    ISourceCascadePendingGate? cascadeGate = null,

    // States of the other months a sheet reads (`OldNumbersRead`); `null` - test factories.
    IPeriodStore? periods = null,
    IWorkflowStore? workflow = null,

    // Which columns of two versions are one renamed column (`SharedOnceAsync`); `null` - test factories: only by the codes.
    IColumnPathMapper? columnPaths = null,

    // Which other months a finding may name; `null` - test factories.
    Workflow.MonthsByVersion? monthsByVersion = null)
{
    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (AC-2; поглинає validation-after-recalc): збережена перевірка — КЕШ. «Результати методологій
    /// застаріли» (<c>ECR-SUB-4221</c>) береться з ЖИВОЇ свіжості (<see cref="Issues.SheetMonthState"/>, та сама перевірка, що й у
    /// поданні), а не зі знімка; перевірка, старша за зміну входів чи прогін, позначається «застаріла». Знімок ніколи не перемагає
    /// живу свіжість. <c>null</c>-залежності (тестові фабрики) — збережене як є.
    /// </summary>
    private async Task<List<ValidationMessage>> ReconcileAsync(
        List<ValidationMessage> stored, DateTime validatedAt, Security.AccessProfile profile, long documentId, PeriodKey periodKey,
        YearFacts? year, CancellationToken ct)
    {
        if (methodologies is null || rowStore is null)
        {
            return stored;
        }

        // ✎ огляд MED-4a: спершу свіжість УСЬОГО документа (≤ 2 SQL). Свіжий документ — жоден аркуш не застарілий (замикання
        // аркуша — підмножина документа), тож поаркушева перевірка йде лише коли документ застарів.
        var freshness = year?.Freshness.GetValueOrDefault(periodKey.Value)
            ?? await Issues.SheetMonthState
                .FreshnessAsync(methodologies, documentId, periodKey.Value, tableDefIds: null, ct)
                .ConfigureAwait(false);
        var names = year?.Names ?? new Workflow.PeriodNames(periods, documentId);
        IReadOnlyList<ValidationMessage> live = [];
        var mustAsk = year?.Asked.Contains(periodKey.Value)
            ?? await MustAskSheetsAsync(
                documentId, periodKey.Value, new Dictionary<int, CalculationFreshness> { [periodKey.Value] = freshness }, ct).ConfigureAwait(false);
        if (mustAsk || stored.Exists(m => Workflow.SubmitBlockChecks.IsAboutOtherMonths(m.MessageKey)))
        {
            var instances = (year?.Instances.GetValueOrDefault(periodKey.Value)
                             ?? await rowStore.GetTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false))
                .Where(i => i.SheetCopyId is null)
                .ToList();
            if (instances.Count > 0)
            {
                var versionId = instances[0].TemplateVersionId;
                var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
                live = await Issues.SheetMonthState.LiveStaleMessagesAsync(
                        new Issues.StaleCheckDependencies(
                            methodologies, templateVersions, scriptRuntime, access, profile, periods, monthRouter, workflow, names, monthsByVersion),
                        snapshot, versionId, instances.Select(i => i.TableDefId).ToHashSet(), documentId, periodKey.Value, ct,
                        year?.Bindings, year?.Freshness ?? new Dictionary<int, CalculationFreshness> { [periodKey.Value] = freshness }, year: year?.Sheets)
                    .ConfigureAwait(false);
            }
        }

        // ✎ огляд MED-3 (b30): момент зміни входів рахується по всьому документу — звуженому читачеві без нього.
        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var narrowed = scope is not null && DocumentSheetVisibility.IsProjectNarrowed(scope.InPeriod(periodKey));
        // ✎ live b39 A: збережені тимчасові ворота ("документ перераховується") — лише кеш: рахуються наново (лише коли вони є в знімку).
        var gates = stored.Exists(Issues.SheetMonthState.IsTransientGate)
            ? await Issues.SheetMonthState.LiveGatesAsync(
                sourceMonthGate, cascadeGate, documentId, periodKey.Value, ct,
                token => RecalculateDocumentHandler.MayRecalculateWholeAsync(access, profile, documentId, periodKey, token),
                SourceDocumentNames.For(access, profile), NamedMonths.For(access, profile, documents), names).ConfigureAwait(false)
            : null;
        return Issues.SheetMonthState.Reconcile(
            stored, live, Issues.SheetMonthState.ValidationCache(validatedAt, freshness), revealChangedAt: !narrowed, gates);
    }

    /// <summary>What <see cref="ReconcileAsync"/> asks of each month, read once for all months of a year.</summary>
    /// <param name="Freshness">Freshness of the whole document per month.</param>
    /// <param name="Asked">Months whose sheets are asked.</param>
    /// <param name="Instances">Tables of the months whose sheets are asked.</param>
    /// <param name="Bindings">Methodologies of those tables; <c>null</c> - the store knows no approvals (a test double).</param>
    /// <param name="Sheets">What the sheets of those months are asked for.</param>
    /// <param name="Names">Names of the periods.</param>
    private sealed record YearFacts(
        IReadOnlyDictionary<int, CalculationFreshness> Freshness,
        IReadOnlyCollection<int> Asked,
        IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>> Instances,
        ResultBindings? Bindings,
        Issues.SheetsOfYear Sheets,
        Workflow.PeriodNames Names);

    private async Task<YearFacts?> ReadFactsAsync(long documentId, IReadOnlyList<int> months, CancellationToken ct)
    {
        if (methodologies is null || rowStore is null || months.Count < 2)
        {
            return null;
        }

        var freshness = await Issues.SheetMonthState
            .FreshnessManyAsync(methodologies, documentId, months, tableDefIds: null, ct).ConfigureAwait(false);
        var asked = new List<int>();
        foreach (var month in months)
        {
            if (await MustAskSheetsAsync(documentId, month, freshness, ct).ConfigureAwait(false))
            {
                asked.Add(month);
            }
        }

        var names = new Workflow.PeriodNames(periods, documentId);
        var sheets = new Issues.SheetsOfYear(methodologies, access, documentId, asked);
        if (asked.Count == 0)
        {
            return new YearFacts(freshness, asked, new Dictionary<int, IReadOnlyList<TableInstanceRef>>(), null, sheets, names);
        }

        var instances = await rowStore.GetTableInstancesOfPeriodsAsync(documentId, asked, ct).ConfigureAwait(false);
        var tables = instances.Values.SelectMany(i => i).Where(i => i.SheetCopyId is null).Select(i => i.TableDefId).Distinct().ToList();
        var bindings = tables.Count == 0
            ? null
            : await ResultBindings.ReadWithoutVersionsAsync(methodologies, documentId, asked, tables, ct).ConfigureAwait(false);
        return new YearFacts(freshness, asked, instances, bindings, sheets, names);
    }

    /// <summary>
    /// ⛔ A run of one sheet is newer than the changes of the others: the month as a whole looks up to date then. F335: and a rule of the month may read
    /// an old result of another month, which stops its submission; the state of the other months is read only for such a rule.
    /// </summary>
    private async Task<bool> MustAskSheetsAsync(
        long documentId, int month, IReadOnlyDictionary<int, CalculationFreshness> known, CancellationToken ct)
    {
        if (!known.TryGetValue(month, out var freshness))
        {
            return false;
        }

        if (freshness.MayHaveSheetBehind)
        {
            return true;
        }

        if (monthRouter is null
            || await monthRouter.GetDocumentAsync(documentId, new PeriodKey(month), ct).ConfigureAwait(false) is not { } document
            || !monthRouter.RoutesComputedVersion(document.TemplateVersionId))
        {
            return false;
        }

        var snapshot = await metadata.GetAsync(document.TemplateVersionId, ct).ConfigureAwait(false);
        return await Issues.SheetMonthState.MayReadOldResultsOfOtherMonthsAsync(
            templateVersions, snapshot, document.TemplateVersionId, onlyTables: null, month,
            new Workflow.OldNumbersRead(
                methodologies!, templateVersions, snapshot, document.TemplateVersionId, documentId, month, periods, yearLayout: true, known: known),
            ct).ConfigureAwait(false);
    }

    private static bool IsLegacyCheck(ValidationMessage m)
        => m.SourceTableDefId is null && m.RuleCode.StartsWith("REL-", StringComparison.Ordinal);

    /// <summary>Право на перегляд документа(`02-contracts.md` §9).</summary>
    public const string Permission = "Document.View";

    /// <summary>
    /// Останній результат; <c>null</c> — перевірку за цей період ще не
    /// запускали.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyList<ValidationMessage>?> HandleAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
        => (await ReadAsync(documentId, periodKey, ct).ConfigureAwait(false))?.Messages;

    /// <summary>
    /// ✎ LAND-YEAR L6: «річний режим» Issues — останні результати перевірки ВСІХ місяців року документа річної розкладки
    /// разом, кожне зауваження з періодом прогону, що його дав; <c>null</c> — жоден місяць ще не перевіряли.
    /// </summary>
    /// <remarks>
    /// <para>Кожен місяць читається тим самим <see cref="ReadAsync"/> — з межами читання СВОГО місяця (D-214) і мовою читача;
    /// ключ знахідки — місяць, рівень, правило, таблиця, рядок, колонка, текст: однакова комірка в різних місяцях — різні
    /// знахідки. Момент результату — найновіший прогін.</para>
    /// <para>Інша розкладка (або роутер вимкнено) — результат одного періоду <paramref name="periodKey"/>, кожне зауваження
    /// з цим періодом.</para>
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період перегляду (його рік задає місяці).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<StoredYearValidationResult?> ReadYearAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        IReadOnlyList<int> months = await YearDocumentPeriods.ResolveAsync(monthRouter, documentId, periodKey, ct).ConfigureAwait(false)
                     ?? [periodKey.Value];

        // ⛔ S-3 (аудит 17.12): рік зводить лише місяці, у яких читач документ бачить (роль, звужена місяцями); решта не
        // читаються й не повертаються. Невидимий документ — 404, як і доти.
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);
        months = await DocumentVisibility.VisiblePeriodsAsync(access, profile, documents, documentId, months, ct).ConfigureAwait(false);

        // The limits of each month ask for the version of that month: one query for all of them.
        if (monthRouter is not null)
        {
            await monthRouter.PrimeDocumentsAsync(documentId, months, ct).ConfigureAwait(false);
        }

        var facts = await ReadFactsAsync(documentId, months, ct).ConfigureAwait(false);
        var runs = new List<(int Period, StoredValidationResult Stored)>(months.Count);
        foreach (var month in months)
        {
            if (await ReadMonthAsync(documentId, new PeriodKey(month), facts, ct).ConfigureAwait(false) is { } result)
            {
                runs.Add((month, result));
            }
        }

        if (runs.Count == 0)
        {
            return null;
        }

        // ✎ P-1204-ISSUES-FINAL (AC-1): місяць — частина ключа. Однакова комірка з різних місяців — РІЗНІ знахідки: інакше
        // знахідка грудня, перекрита новішим прогоном січня, губила свій період і поверталася/зникала не з того місяця.
        var seen = new HashSet<(int, Ecr.Domain.Enums.ValidationSeverity, string, int, string?, string?, string)>();
        var messages = new List<PeriodValidationMessage>();
        var newestFirst = runs.OrderByDescending(r => r.Stored.RunAt).ThenByDescending(r => r.Period).ToList();
        foreach (var (period, result) in newestFirst)
        {
            foreach (var m in result.Messages)
            {
                if (seen.Add((period, m.Severity, m.RuleCode, m.TableDefId, m.RowKey, m.ColumnCode, m.Message)))
                {
                    messages.Add(new PeriodValidationMessage(m, period));
                }
            }
        }

        messages = await SharedOnceAsync(documentId, messages, newestFirst.ConvertAll(r => (r.Period, r.Stored.RunAt)), ct).ConfigureAwait(false);
        return new StoredYearValidationResult(
            [.. messages.OrderBy(m => m.PeriodKey)], runs.Max(r => r.Stored.RunAt), [.. runs.Select(r => r.Period).Order()]);
    }

    /// <summary>
    /// F82: a number shared by the year is judged by the check of each month, and it is one number. The last check decides, with nothing found too, so a
    /// corrected number goes with the next check. Out are the months whose sheet is submitted (the page shows no findings of it) and those without
    /// tables of the sheet, whose check has judged nothing. Of checks at one time: the most such numbers, then the later month. The same rule as
    /// in the list of documents (<c>18-document-issue-counts.sql</c>). A finding stands with the first month that has it.
    /// </summary>
    /// <remarks>
    /// The months may stand on two versions of the template, where the table and its sheet have other ids: they are compared by their codes, and a
    /// column that the move renamed by what the move has kept of it.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="messages">Findings of all months, the newest check first.</param>
    /// <param name="checks">When each month was checked.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<List<PeriodValidationMessage>> SharedOnceAsync(
        long documentId, List<PeriodValidationMessage> messages, List<(int Period, DateTime RunAt)> checks, CancellationToken ct)
    {
        var candidates = messages.FindAll(m => UnitLimitIssues.SharedSheetOf(m.Message) is not null);
        if (candidates.Count == 0 || checks.Count < 2)
        {
            return messages;
        }

        var months = checks.ConvertAll(c => c.Period);
        var (sheetCodes, tableCodes, sheetsOfTables, columnIds) = await CodesOfVersionsAsync(documentId, months, candidates, ct).ConfigureAwait(false);
        var oneColumn = await RenamedAsync(documentId, candidates, columnIds, NameOf, ct).ConfigureAwait(false);

        // Two commands, only when there are such numbers and more than one month was checked.
        var submitted = workflow is null
            ? []
            : (await workflow.GetSheetsForPeriodsAsync(documentId, months, ct).ConfigureAwait(false))
                .SelectMany(m => m.Value
                    .Where(s => s.SheetCopyId is null && s.Status is DocumentStatus.Submitted or DocumentStatus.Approved)
                    .Select(s => (m.Key, SheetOf(s.SheetDefId))))
                .ToHashSet();

        var judged = rowStore is null
            ? null
            : (await rowStore.GetTableInstancesOfPeriodsAsync(documentId, months, ct).ConfigureAwait(false))
                .SelectMany(m => m.Value.Where(i => i.SheetCopyId is null).Select(i => (m.Key, sheetsOfTables.GetValueOrDefault(i.TableDefId))))
                .ToHashSet();

        var runAt = checks.ToDictionary(c => c.Period, c => c.RunAt);
        var dropped = new HashSet<PeriodValidationMessage>(ReferenceEqualityComparer.Instance);
        var kept = new List<PeriodValidationMessage>();
        foreach (var sheet in candidates.GroupBy(m => SheetOf(UnitLimitIssues.SharedSheetOf(m.Message)!.Value)))
        {
            dropped.UnionWith(sheet);
            var numbers = sheet.CountBy(m => m.PeriodKey).ToDictionary();

            // All of them submitted: the page hides the findings itself.
            var open = months.FindAll(m => !submitted.Contains((m, sheet.Key)));
            open = open.Count == 0 ? months : open;
            var deciding = open
                .Where(m => numbers.ContainsKey(m) || judged is null || judged.Contains((m, sheet.Key)))
                .OrderByDescending(m => runAt[m]).ThenByDescending(m => numbers.GetValueOrDefault(m)).ThenByDescending(m => m)
                .FirstOrDefault();
            var shown = sheet.Where(m => open.Contains(m.PeriodKey)).ToList();
            var firsts = shown.GroupBy(KeyOf).ToDictionary(g => g.Key, g => g.MinBy(m => m.PeriodKey)!);
            foreach (var found in shown.Where(m => m.PeriodKey == deciding).DistinctBy(KeyOf))
            {
                var first = firsts[KeyOf(found)];
                kept.Add(new PeriodValidationMessage(
                    found.Message with { TableDefId = first.Message.TableDefId, ColumnCode = first.Message.ColumnCode }, first.PeriodKey));
            }
        }

        return [.. messages.Where(m => !dropped.Contains(m)), .. kept];

        ((string Table, string? Column) Column, string? RowKey) KeyOf(PeriodValidationMessage m) => (ColumnOf(m), m.Message.RowKey);
        (string Table, string? Column) ColumnOf(PeriodValidationMessage m)
            => m.Message.ColumnCode is { } code && oneColumn.TryGetValue((m.Message.TableDefId, code), out var id) ? (IdOf(id), null) : NameOf(m);
        (string Table, string? Column) NameOf(PeriodValidationMessage m)
            => (tableCodes.GetValueOrDefault(m.Message.TableDefId, IdOf(m.Message.TableDefId)), m.Message.ColumnCode);
        string SheetOf(int id) => sheetCodes.GetValueOrDefault(id, IdOf(id));
        static string IdOf(int id) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"#{id}");
    }

    /// <summary>
    /// For each column of the findings the one id that stands for it in all versions, also under the name a move gave it; empty - the names say the same.
    /// By the ids, not by the names: a move can give a column the name another one had. One question, and only when a row has findings under different
    /// names in two versions.
    /// </summary>
    private async Task<Dictionary<(int TableDefId, string Code), int>> RenamedAsync(
        long documentId, List<PeriodValidationMessage> findings, Dictionary<(int TableDefId, string Code), int> columnIds,
        Func<PeriodValidationMessage, (string Table, string? Column)> nameOf, CancellationToken ct)
    {
        if (columnPaths is null || columnIds.Count == 0
            || !findings.GroupBy(m => m.Message.RowKey).Any(g => g.Select(nameOf).Distinct().Skip(1).Any()
                && g.Select(m => m.Message.TableDefId).Distinct().Skip(1).Any()))
        {
            return [];
        }

        var one = new Dictionary<int, int>();
        foreach (var m in findings)
        {
            if (m.Message.ColumnCode is { } code && columnIds.TryGetValue((m.Message.TableDefId, code), out var id))
            {
                one[id] = id;
            }
        }

        // The newer column knows the older one, not the other way round.
        foreach (var (id, lineage) in await columnPaths.LineageAsync([.. one.Keys], documentId, ct).ConfigureAwait(false))
        {
            foreach (var other in lineage.Where(one.ContainsKey))
            {
                var (from, to) = (one[other], one[id]);
                foreach (var same in one.Where(p => p.Value == from).Select(p => p.Key).ToList())
                {
                    one[same] = to;
                }
            }
        }

        return columnIds.Where(c => one.ContainsKey(c.Value)).ToDictionary(c => c.Key, c => one[c.Value]);
    }

    /// <summary>
    /// Codes of the sheets, and of the tables with their sheet, and the ids of the columns of the findings by their code, in the versions of the checked
    /// months. No query: the versions of the months are known to the router and their structure to the cache.
    /// </summary>
    private async Task<(Dictionary<int, string> Sheets, Dictionary<int, string> Tables, Dictionary<int, string> SheetsOfTables, Dictionary<(int TableDefId, string Code), int> Columns)>
        CodesOfVersionsAsync(long documentId, List<int> months, List<PeriodValidationMessage> findings, CancellationToken ct)
    {
        var (sheets, tables, sheetsOfTables) = (new Dictionary<int, string>(), new Dictionary<int, string>(), new Dictionary<int, string>());
        var columns = new Dictionary<(int TableDefId, string Code), int>();
        var named = findings.Select(m => m.Message.TableDefId).ToHashSet();
        if (monthRouter is null)
        {
            return (sheets, tables, sheetsOfTables, columns);
        }

        var versions = new HashSet<int>();
        foreach (var month in months)
        {
            if (await monthRouter.GetDocumentAsync(documentId, new PeriodKey(month), ct).ConfigureAwait(false) is not { } document
                || !versions.Add(document.TemplateVersionId))
            {
                continue;
            }

            foreach (var sheet in (await metadata.GetAsync(document.TemplateVersionId, ct).ConfigureAwait(false)).Sheets)
            {
                sheets[sheet.Id] = sheet.Code;
                foreach (var table in sheet.Tables)
                {
                    tables[table.Id] = $"{sheet.Code}/{table.Code}";
                    sheetsOfTables[table.Id] = sheet.Code;
                    foreach (var column in named.Contains(table.Id) ? table.Columns : [])
                    {
                        columns[(table.Id, column.Code)] = column.Id;
                    }
                }
            }
        }

        return (sheets, tables, sheetsOfTables, columns);
    }

    /// <summary>
    /// Останній результат разом із моментом прогону; <c>null</c> — перевірку за цей період ще не запускали.
    /// </summary>
    /// <remarks>
    /// ✎ UAT 08.11 (d4): порожній перелік Issues має казати, КОЛИ була остання перевірка. Момент прогону
    /// (<c>wf.ValidationResult.RunAt</c>, UTC) зберігався завжди, але не доходив до клієнта.
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<StoredValidationResult?> ReadAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => ReadMonthAsync(documentId, periodKey, year: null, ct);

    private async Task<StoredValidationResult?> ReadMonthAsync(
        long documentId, PeriodKey periodKey, YearFacts? year, CancellationToken ct)
    {
        // ⛔ Ті самі дві перевірки, що й у самої валідації (`A7-53`, `ФВ-6.13`):
        // список зауважень несе підписи рядків і колонок, тобто ЗМІСТ
        // документа. Читати збережений результат має право рівно той, хто мав
        // би право його порахувати.
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ B-08: невидимий документ — 404, як і `GET /documents/{id}`, а не 403
        // «NoGrant»: різниця відповідей сама розкривала б, що документ існує.
        // ⛔ S-3 (аудит 17.12): і в ПЕРІОДІ — роль, звужена місяцями, поза своїми місяцями збереженої перевірки не бачить.
        await DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, periodKey.Value, Permission, ct)
            .ConfigureAwait(false);

        var summary = await Issues.SheetMonthState
            .LatestValidationAsync(results, documentId, periodKey.Value, ct).ConfigureAwait(false);

        if (summary is null)
        {
            return null;
        }

        // ⚠ «Перевірку не запускали» і «перевірка не знайшла зауважень» —
        // РІЗНІ відповіді, і другу не можна показувати замість першої: зелений
        // напис «зауважень немає» під документом, який ніхто не перевіряв, —
        // це та сама неправда, що й порожній дашборд замість збою (`A7-04`).
        var stored = await ReconcileAsync(
                JsonSerializer.Deserialize<List<ValidationMessage>>(summary.MessagesJson) ?? [], summary.RunAt, profile, documentId,
                periodKey, year, ct)
            .ConfigureAwait(false);

        // ⛔ S6 (ФВ-6.6): підсумок збережено цілком (його читає подання), а
        // читачеві віддаються лише повідомлення про таблиці й колонки, які він
        // бачить — той самий фільтр, що й у `ValidateDocumentHandler`.
        var readable = stored.Count == 0
            ? null
            : await MonthOwnerReadScope.InPeriodAsync(
                    monthRouter, metadata, documentId, periodKey,
                    await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
        // ⛔ Приховані помилки — одним знеособленим зауваженням
        // (`HiddenValidationIssues`), а не мовчки: інакше читач, чиї зауваження
        // всі під забороною, бачить «зауважень немає» при заблокованому поданні.
        // Таблиці 0 у знімку немає, тож перерезолв нижче його текст не чіпає.
        // ⛔ T1-01: збережені ДО фіксу Check-повідомлення не мають джерела — відновлюємо з зв'язку за кодом
        // REL-…; невідомий зв'язок — fail-closed (ховаємо, коли читач має бодай одну заборону).
        var unresolved = new HashSet<ValidationMessage>(ReferenceEqualityComparer.Instance);
        if (readable is not null && stored.Exists(m => IsLegacyCheck(m)))
        {
            var versionId = await DocumentPeriodVersion.GetAsync(documents, documentId, periodKey.Value, ct).ConfigureAwait(false);
            var sources = new Dictionary<string, (int Table, string? Column)>(StringComparer.Ordinal);
            foreach (var relation in await templateVersions.ListTableRelationsAsync(versionId, ct).ConfigureAwait(false))
            {
                if (relation.RelationKind == Ecr.Domain.Enums.TableRelationKind.Check)
                {
                    var spec = Templates.RelationSpecParser.ParseCheck(relation.MapJson);
                    sources["REL-" + relation.Code] = (relation.SourceTableDefId, spec.IsOk ? spec.Value!.Left : null);
                }
            }

            for (var i = 0; i < stored.Count; i++)
            {
                if (!IsLegacyCheck(stored[i]))
                {
                    continue;
                }

                if (sources.TryGetValue(stored[i].RuleCode, out var src))
                {
                    stored[i] = stored[i] with { SourceTableDefId = src.Table, SourceColumnCode = src.Column };
                }
                else
                {
                    unresolved.Add(stored[i]);
                }
            }
        }

        var anyHidden = readable is not null && (readable.HiddenTableIds().Count > 0 || readable.HiddenColumnIds().Count > 0);
        var messages = readable is null
            ? stored
            : HiddenValidationIssues.ForViewer(
                stored, m => HiddenValidationIssues.CanSee(readable, m) && !(anyHidden && unresolved.Contains(m)));

        if (messages.Count == 0)
        {
            // ⚡ Дешевий шлях «зауважень немає»: жодного походу в
            // IDocumentStore/IMetadataCache не потрібно.
            return new StoredValidationResult(messages, summary.RunAt);
        }

        // ⛔ B-11 follow-up: перерезолвити Message мовою ПОТОЧНОГО читача за
        // живим знімком версії шаблону, а не довіряти застарілому тексту,
        // збереженому мовою того, хто запустив перевірку.
        var templateVersionId = await DocumentPeriodVersion.GetAsync(documents, documentId, periodKey.Value, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);

        var rulesByKey = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .SelectMany(t => t.ValidationRules)
            .ToDictionary(r => (r.TableDefId, r.Code), r => r);

        var language = currentUser.Language;

        // ⛔ T2-07 / T3-03 / T4-06: повідомлення двигуна (Check, структурні, зламане правило) зберігають
        // `MessageKey` + `Params` — текст збирається ТУТ мовою читача з каталогу. Маскування прихованого
        // вже відбулося вище: значення недоступного джерела (лише в `Params`) сюди не доходять. Старий
        // збережений результат без ключа лишає текст як є.
        var catalog = messages.Any(m => m.MessageKey is not null)
            ? await uiStrings.GetAsync(language, ct).ConfigureAwait(false)
            : null;

        var columnNames = ValidationColumnHeaders.Reader(snapshot, language);

        // ✎ D-584: заголовок колонки мовою читача — Issues не показує коду колонки й не міняє вигляду, коли прийде зріз.
        return new StoredValidationResult(
            ValidationColumnHeaders.With(messages
                .Select(m => rulesByKey.TryGetValue((m.TableDefId, m.RuleCode), out var rule)
                    ? m with { Message = rule.MessageL10n.Get(language) ?? rule.Code }
                    // Правило видалили/перейменували з часу останньої перевірки —
                    // лишаємо збережений текст (запасний варіант, не виняток).
                    : ValidationMessageTemplates.Localize(m, language, catalog, columnNames(m))), snapshot, language),
            summary.RunAt);
    }
}

/// <summary>Збережений результат перевірки для читача.</summary>
/// <param name="Messages">Зауваження, видимі читачеві, його мовою.</param>
/// <param name="RunAt">Момент прогону (UTC).</param>
public sealed record StoredValidationResult(IReadOnlyList<ValidationMessage> Messages, DateTime RunAt);

/// <summary>✎ LAND-YEAR L6: зауваження річного режиму з періодом прогону, що його дав.</summary>
/// <param name="Message">Зауваження (видиме читачеві, його мовою).</param>
/// <param name="PeriodKey">Період прогону перевірки (місяць року).</param>
public sealed record PeriodValidationMessage(ValidationMessage Message, int PeriodKey);

/// <summary>✎ LAND-YEAR L6: збережені результати перевірки місяців року разом.</summary>
/// <param name="Messages">Зауваження всіх місяців без повторів, за періодом.</param>
/// <param name="RunAt">Найновіший прогін (UTC).</param>
/// <param name="ValidatedPeriods">Місяці, які перевіряли, за зростанням.</param>
public sealed record StoredYearValidationResult(
    IReadOnlyList<PeriodValidationMessage> Messages, DateTime RunAt, IReadOnlyList<int> ValidatedPeriods);
