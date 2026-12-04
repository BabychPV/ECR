// src/Ecr.Application/Documents/ClosedYearAnchorRule.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ LAND-YEAR B24 (винесено з <see cref="RecalculateDocumentHandler"/> для P-1204-ISSUES-ONE-SOURCE): закритий місяць — ЯКІР року
/// (найменший ключ календаря року) документа річної розкладки, а рік ще не закритий
/// (<see cref="Security.AnnualPeriodRule.AnchorWritesAnnualTargets"/>) — тобто правку не-місячних колонок якоря дозволено.
/// </summary>
/// <remarks>
/// ⛔ Одне правило для кнопки «Перерахувати» і для «перерахується» в чипі (AC-3: правку дозволено ⇒ перерахунок дозволено) —
/// інакше чип казав би «закрито, не перераховується», а кнопка рахувала. Без реєстру розкладок (чи жодної річної версії) —
/// <c>false</c> без жодного запиту. Версія — ПЕРІОДУ (<see cref="IProjectVersionTimeline"/>), не «чинна» проєкту.
/// </remarks>
public sealed class ClosedYearAnchorRule(
    IDocumentStore documents,
    IPeriodStore periods,
    Security.IAccessDecisionService access,
    ITemplateLayoutRegistry? layouts = null,
    IProjectVersionTimeline? timeline = null,
    IYearEditWindowFacts? yearWindow = null,
    IRowStore? rows = null,
    IMetadataCache? metadata = null)
{
    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (квіз людини 04.12): ручний перерахунок закритого якоря відкритого року ЦІЛИМ (методології й
    /// місячне) — лише тому, хто МОЖЕ правити цей аркуш у цьому місяці: те саме рішення <c>EditRules</c>, що й PATCH
    /// (<see cref="Security.IAccessDecisionService.CanEditSlicesAsync"/>), хоч одна комірка екземплярів аркуша (чи документа, якщо
    /// аркуш не названо) дозволена. Читач без права правки — ні (чип: «закрито», кнопка неактивна, запит — відмова).
    /// </summary>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Закритий якір.</param>
    /// <param name="sheetDefId">Аркуш перерахунку; <c>null</c> — увесь документ (досить права правки хоч одного аркуша).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>false</c> і без сховищ рядків/метаданих (закрито за замовчуванням).</returns>
    public async Task<bool> EditorMayRecalculateAsync(
        Security.AccessProfile profile, long documentId, PeriodKey periodKey, int? sheetDefId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (rows is null || metadata is null)
        {
            return false;
        }

        var instances = (await rows.GetTableInstancesAsync(documentId, periodKey, ct).ConfigureAwait(false))
            .Where(i => i.SheetCopyId is null)
            .ToList();
        if (instances.Count > 0 && sheetDefId is { } sheetId)
        {
            var snapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
            var tables = snapshot.Sheets.Where(s => s.Id == sheetId).SelectMany(s => s.Tables).Select(t => t.Id).ToHashSet();
            instances = [.. instances.Where(i => tables.Contains(i.TableDefId))];
        }

        if (instances.Count == 0)
        {
            return false;
        }

        var decisions = await access
            .CanEditSlicesAsync(profile, [.. instances.Select(i => i.TableInstanceId)], ct)
            .ConfigureAwait(false);
        return decisions.Values.Any(slice => slice.Values.Any(d => d.IsAllowed));
    }

    /// <summary>Чи закритий <paramref name="periodKey"/> — якір відкритого року річної розкладки документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Закритий місяць.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<bool> WritesAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        if (layouts is not { HasAny: true }
            || timeline is null
            || await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false) is not { } projectId
            || !layouts.IsYearVersion(await timeline.VersionOfAsync(
                projectId, await documents.FindTemplateIdAsync(documentId, ct).ConfigureAwait(false), periodKey.Value, ct)
                .ConfigureAwait(false)))
        {
            return false;
        }

        var year = (await periods.GetPeriodStatesAsync(projectId, periodKey: null, ct).ConfigureAwait(false))
            .Where(p => p.PeriodKey / 100 == periodKey.Year)
            .ToList();

        if (year.Count == 0 || year.Min(p => p.PeriodKey) != periodKey.Value)
        {
            return false;
        }

        if (yearWindow is not null
            && await yearWindow.StateAsync(documentId, periodKey.Year, ct).ConfigureAwait(false) is { } windowState)
        {
            // ✎ b14 (огляд H-2): шаблон із вікном року — якір пишеться, доки вікно Open/Grace, як і правка.
            return windowState is Domain.Enums.PeriodState.Open or Domain.Enums.PeriodState.Grace;
        }

        return Security.AnnualPeriodRule.AnchorWritesAnnualTargets(
            Domain.Enums.PeriodState.Closed, year.Select(p => p.State));
    }
}
