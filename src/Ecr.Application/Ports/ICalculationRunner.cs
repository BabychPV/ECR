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
    /// <summary>Executes a run and returns the per-module profile.</summary>
    /// <param name="calculationRunId">Run already created by the caller.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="bindings">Methodology bindings to document tables.</param>
    /// <param name="progress">Progress channel for the UI.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Profile — always filled (J-1).</returns>
    public Task<ModuleProfile> RunAsync(
        long calculationRunId,
        long documentId,
        PeriodKey periodKey,
        IReadOnlyList<CalculationBindingRef> bindings,
        IJobProgress progress,
        CancellationToken ct);

    /// <summary>
    /// Executes a run, reading registries as of the run moment (RT-23a, <c>D-158</c>).
    /// </summary>
    /// <param name="calculationRunId">Run already created by the caller.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="bindings">Methodology bindings to document tables.</param>
    /// <param name="progress">Progress channel for the UI.</param>
    /// <param name="registryAsOfUtc">
    /// <c>CalculationRun.RegistryAsOfUtc</c>: all registries of the run are read
    /// <c>FOR SYSTEM_TIME AS OF</c> this moment (AC-7); <c>null</c> — current data.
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
    /// ✎ b29 recalc-whole-doc (AC-1): builds the schedule of the period's methodologies BEFORE the formula phase and refuses if it is impossible
    /// (a cycle of result reads between methodologies, <c>ECR-CALC-0422 scriptResultCycle</c>): the run then writes NOTHING —
    /// no formula cells, no results.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="bindings">The same bindings that will go into <c>RunAsync</c> for this period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Completion of the check.</returns>
    /// <remarks>The default implementation checks nothing — this is how fakes in tests that do not build a schedule behave.</remarks>
    public Task EnsureSchedulableAsync(
        long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, CancellationToken ct)
        => Task.CompletedTask;
}

/// <summary>Binding of a methodology to a document table.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="MethodologyId">Methodology; the version is chosen by the resolver by date.</param>
public sealed record CalculationBindingRef(long TableInstanceId, int MethodologyId);
