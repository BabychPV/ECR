// src/Ecr.Application/Ports/ICalculationRunner.cs

using Ecr.Application.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Executor of a calculation run.
/// </summary>
/// <remarks>
/// ⚠ A port, not a direct reference. The recalculation job lives in
/// <c>Ecr.Infrastructure</c>, the orchestrator in <c>Ecr.Calculations</c>, and these are
/// **sibling** projects: both depend on <c>Ecr.Application</c> and do not see
/// each other. A direct reference would tie them sideways and break the dependency
/// direction that the architecture test checks.
/// <para>
/// The same reason as for <c>ICalculationModule</c>: the application states what
/// must happen, without knowing who will do it.
/// </para>
/// </remarks>
public interface ICalculationRunner
{
    /// <summary>Виконує прогін і повертає профіль по модулях.</summary>
    /// <param name="calculationRunId">Прогін, уже створений викликачем.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="bindings">Прив'язки методологій до таблиць документа.</param>
    /// <param name="progress">Канал прогресу для UI.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Профіль — заповнюється завжди (J-1).</returns>
    public Task<ModuleProfile> RunAsync(
        long calculationRunId,
        long documentId,
        PeriodKey periodKey,
        IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress,
        CancellationToken ct);

    /// <summary>
    /// Виконує прогін, читаючи довідники станом на момент прогону (RT-23a, <c>D-158</c>).
    /// </summary>
    /// <param name="calculationRunId">Прогін, уже створений викликачем.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="bindings">Прив'язки методологій до таблиць документа.</param>
    /// <param name="progress">Канал прогресу для UI.</param>
    /// <param name="registryAsOfUtc">
    /// <c>CalculationRun.RegistryAsOfUtc</c>: усі довідники прогону читаються
    /// <c>FOR SYSTEM_TIME AS OF</c> цього моменту (AC-7); <c>null</c> — поточні дані.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Profile — always filled (J-1).</returns>
    /// <remarks>
    /// ⚠ An overload with a default implementation, not an optional parameter: the cancellation
    /// token must stay last (CA1068), and an optional parameter before it
    /// is impossible. The default implementation discards the moment — this is how implementations that
    /// do not read registries (fakes in tests) behave, and their calls do not change.
    /// </remarks>
    public Task<ModuleProfile> RunAsync(
        long calculationRunId,
        long documentId,
        PeriodKey periodKey,
        IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress,
        DateTime? registryAsOfUtc,
        CancellationToken ct)
        => RunAsync(calculationRunId, documentId, periodKey, bindings, progress, ct);

    /// <summary>
    /// ✎ b29 recalc-whole-doc (AC-1): складає розклад методологій періоду ДО фази формул і відмовляє, якщо він неможливий
    /// (цикл читання результатів між методологіями, <c>ECR-CALC-0422 scriptResultCycle</c>): прогін тоді не пише НІЧОГО —
    /// ні комірок формул, ні результатів.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="bindings">Ті самі прив'язки, що підуть у <c>RunAsync</c> цього періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Завершення перевірки.</returns>
    /// <remarks>Типова реалізація нічого не перевіряє — так поводяться фейки в тестах, що розкладу не складають.</remarks>
    public Task EnsureSchedulableAsync(
        long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// Results of the whole year that the next <c>RunAsync</c> of this run writes with their present numbers, because an approved month
    /// shows them. An implementation that writes no results has nothing to do.
    /// </summary>
    /// <param name="calculationRunId">Run.</param>
    /// <param name="held">Held results of one document.</param>
    public void HoldResults(long calculationRunId, IReadOnlyList<HeldYearResults> held)
    {
    }

    /// <summary>
    /// A run that calculates only a part of a month works with the position of the switch of hidden owners the rest of the month was calculated with (F400):
    /// otherwise one month would show numbers of both. Said before <c>RunAsync</c> of this run; not said - the present position.
    /// </summary>
    /// <param name="calculationRunId">Run.</param>
    /// <param name="givesReason">The position.</param>
    public void KeepHiddenGivesReason(long calculationRunId, bool givesReason)
    {
    }
}

/// <summary>Прив'язка методології до таблиці документа.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="MethodologyId">Методологія; версію підбирає резолвер за датою.</param>
public sealed record CalculationBindingRef(long TableInstanceId, int MethodologyId);
