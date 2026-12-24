// src/Ecr.Application/Documents/GetCalculationResultsHandler.cs
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Documents;

/// <summary>
/// Числа, які дав розрахунок методологій на цьому документі за цей період.
/// </summary>
/// <remarks>
/// ⛔ Окреме читання, а не поле зрізу таблиці, і це не оформлення, а <c>D-69</c>:
/// результат методології НЕ потрапляє в <c>doc.CellValue</c> — інакше нічний
/// перерахунок писав би десятки мільйонів рядків у партиції документів і
/// роздував <c>aud.CellChange</c>. У документ він приходить посиланням через
/// <c>cfg.CalculationBinding</c>.
///
/// ⛔ Доти побачити результат методології було НІДЕ. Перерахунок завершувався
/// успіхом, число лягало в <c>calc.CalculationResult</c> — і жоден маршрут його
/// не віддавав: єдиним способом переконатися, що методологія порахувала саме
/// те, був <c>SELECT</c> у базі. Тобто приймання «методологія дає правильне
/// число на реальному документі» (директива №09, <c>W6</c>) не мало на чому
/// відбутися.
///
/// ⚠ Право — <c>Calculation.View</c>, а не <c>Document.View</c>. Питання тут не
/// «що в документі», а «що порахувала методологія і якою версією»; саме за цим
/// правом видно й самі методології.
/// </remarks>
public sealed class GetCalculationResultsHandler(
    ICalculationResultStore results,
    IMethodologyStore methodologies,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IRowStore? rowStore = null,
    IArchivedCalculationSnapshot? snapshot = null)
{
    /// <summary>Право на читання результатів розрахунку (`02-contracts.md` §9).</summary>
    public const string Permission = "Calculation.View";

    /// <summary>Віддає числа актуального прогону.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період; результати партиційовані за ним.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Результати в порядку рядка й коду виходу; порожньо — актуального прогону
    /// за цей період немає.
    /// </returns>
    /// <remarks>
    /// ⚠ Порожній перелік, а не <c>404</c>: документ існує, просто його ще не
    /// рахували — або рахували, і жодна методологія до нього не прив'язана.
    /// Помилка тут виглядала б як «документа немає».
    /// </remarks>
    public async Task<IReadOnlyList<CalculationResultDto>> HandleAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        // ⛔ І ГРАНТ на проєкт документа (Q-175, аудит фази 2). `Calculation.View`
        // (а не `Document.View`) відповідає на питання «чи бачить ця людина
        // результати методологій узагалі» — але «яких САМЕ документів» і далі
        // визначає грант на проєкт, так само як для читання самого документа.
        // Без цієї перевірки будь-хто з `Calculation.View` бачив показники
        // викидів чужого проєкту.
        // ⛔ B-08: невидимий документ — 404, як і `GET /documents/{id}`, а не 403
        // «NoGrant»: різниця відповідей сама розкривала б, що документ існує.
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        // ⛔ F-11 (рішення власника 17.12): гарячі результати заархівованого періоду прибирає перенесення в архів після
        // порядкової звірки зі знімком — період із маркером читається зі знімка (тим самим правилом вибору прогону), як і
        // зріз таблиці (P6). Без цього панель результатів заархівованого року була б порожньою.
        var archived = snapshot is not null && await snapshot.IsSnapshotPeriodAsync(periodKey, ct).ConfigureAwait(false);
        var rows = archived
            ? await snapshot!.ReadCurrentAsync(documentId, periodKey, filter: null, ct).ConfigureAwait(false)
            : await results.ReadCurrentAsync(documentId, periodKey, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        // ⛔ Число методології належить колонці, в яку воно прив'язане (`CalculationBinding`), тож
        // читач бачить його лише тоді, коли бачить цю колонку (як зріз таблиці). Вихід без прив'язки
        // для обмеженого читача невизначений — не показується (закрито за замовчуванням).
        var scope = await DocumentSheetVisibility.RestrictingScopeAsync(access, profile, documentId, periodKey, ct).ConfigureAwait(false);
        var narrowed = scope is not null;
        if (scope is not null)
        {
            // Прив'язки заархівованого періоду — зі знімка (зміна прив'язки після архівації архівних цифр не міняє).
            // R4: an approved month - the bindings of its approval.
            var bindings = archived
                ? await ResultBindings.ReadArchivedAsync(methodologies, snapshot!, documentId, periodKey, [periodKey], scope.TableIds(), ct)
                    .ConfigureAwait(false)
                : await ResultBindings.ReadAsync(methodologies, documentId, [periodKey], scope.TableIds(), ct).ConfigureAwait(false);
            var ofAllTables = bindings.OfMonth(periodKey);

            // ⛔ D-401: результат з екземпляром таблиці відсікається точно — прив'язки лише ТІЄЇ таблиці,
            // що дала число (інакше однойменний вихід іншої таблиці з видимою колонкою відкривав би чуже).
            // Результати без екземпляра (прогони до D-401) — як і раніше, за кодом виходу.
            Dictionary<long, TableInstanceRef>? byInstance = null;
            if (rowStore is not null
                && rows.Any(r => r.TableInstanceId is not null)
                && new Ecr.Domain.ValueObjects.PeriodKey(periodKey).IsValid)
            {
                var instances = await rowStore
                    .GetTableInstancesAsync(documentId, new Ecr.Domain.ValueObjects.PeriodKey(periodKey), ct)
                    .ConfigureAwait(false);
                byInstance = instances.ToDictionary(i => i.TableInstanceId);
            }
            rows =
            [
                .. rows.Where(r =>
                {
                    // ⛔ Рядок результату не знає своєї таблиці, тож вихід, прив'язаний і до видимої, і до схованої
                    // колонки, віддається лише коли читані ВСІ прив'язки (known limitation: вузький читач не бачить
                    // такий вихід цілком; точніше відсікання за SourceRowKey -> RowDef — backlog).
                    var instance = r.TableInstanceId is { } id ? byInstance?.GetValueOrDefault(id) : null;
                    var candidates = instance is null
                        ? ofAllTables
                        : bindings.Of(periodKey, instance.SheetCopyId, instance.TableDefId);
                    var matching = candidates.Where(b =>
                        string.Equals(b.OutputCode, r.OutputCode, StringComparison.OrdinalIgnoreCase)
                        && b.VersionIds.Contains(r.MethodologyVersionId)).ToList();
                    return matching.Count > 0 && matching.All(b => scope.CanReadColumn(b.ColumnDefId));
                }),
            ];
            if (rows.Count == 0)
            {
                return [];
            }
        }

        // ⛔ F-05 (четвертий раунд UX): свіжість. Доти після зміни входів панель
        // показувала старі числа як чинні, і документ подавали з результатами,
        // що вже не відповідали даним. Тепер кожне число каже, чи змінилися
        // входи після прогону, що його дав.
        // ⚠ `tableDefIds: null` навмисно: панель показує результати ВСЬОГО
        // документа, тож і свіжість — по всіх таблицях, не по аркушу.
        // ⛔ Н-2 (оракул): свіжість рахується по ВСЬОМУ документу, тож вузький читач (схований аркуш/колонка/
        // період) дізнавався б із `isStale`/`inputsChangedAt`/`changedRegistries`, що змінено вхід поза його видимістю.
        // Для нього свіжість не віддається взагалі (як у `staleResultsCount`: null), а не «по видимих таблицях» —
        // схована колонка у видимій таблиці лишила б той самий витік. Обмеження: вузький читач не бачить застарілості.
        var freshness = narrowed
            ? new CalculationFreshness(null, null)
            : await Issues.SheetMonthState
                .FreshnessAsync(methodologies, documentId, periodKey, tableDefIds: null, ct)
                .ConfigureAwait(false);

        // ⚠ F-21: номер версії й код методології замість голого ідентифікатора.
        var labels = await methodologies
            .GetVersionLabelsAsync([.. rows.Select(r => r.MethodologyVersionId).Distinct()], ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r =>
        {
            var label = labels.GetValueOrDefault(r.MethodologyVersionId);

            return new CalculationResultDto(
                r.MethodologyVersionId,
                r.SourceRowKey,
                r.OutputCode,
                r.Value,
                r.UnitId,
                r.SubstanceEntryId,
                label?.MethodologyCode,
                label?.Version,
                freshness.IsStale,
                freshness.CalculatedAt,
                freshness.InputsChangedAt,
                freshness.ChangedRegistryCodes,
                r.TableInstanceId);
        })];
    }

    /// <summary>Registries changed after the calculation of the month, for a month that has no numbers to carry their codes.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Codes of the registries; empty - nothing changed, or the reader does not see the whole document.</returns>
    /// <remarks>
    /// fx-registry-use-complete: a document calculated only by template formulas has no rows in <see cref="HandleAsync"/>, yet it is
    /// marked as out of date when a registry of its formulas changes. ⛔ A narrowed reader gets nothing, by the same rule as there.
    /// </remarks>
    public async Task<IReadOnlyList<string>> ChangedRegistriesAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, Permission, ct)
            .ConfigureAwait(false);
        if (await DocumentSheetVisibility.IsRestrictedInAsync(access, profile, documentId, periodKey, ct).ConfigureAwait(false))
        {
            return [];
        }

        var freshness = await Issues.SheetMonthState
            .FreshnessAsync(methodologies, documentId, periodKey, tableDefIds: null, ct)
            .ConfigureAwait(false);

        return freshness.ChangedRegistryCodes ?? [];
    }
}
