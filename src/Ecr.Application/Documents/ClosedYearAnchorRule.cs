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
    IYearEditWindowFacts? yearWindow = null)
{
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
