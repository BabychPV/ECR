// src/Ecr.Application/Ports/ICalculationTraceReader.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-565 (PERF-03): reading the written trace — row steps in a run and run profiles (the fact "whose steps were written").
/// </summary>
/// <remarks>
/// ⚠ Minimal read for diagnosing the <c>StepError</c> row issue: "which step failed and with which inputs". The full "Why is this
/// number?" screen (FEATURE-HSE301-VIEW §10.3) is a separate piece of work; it takes the same steps by step address.
/// </remarks>
public interface ICalculationTraceReader
{
    /// <summary>Trace steps of one document row in a run, in order.</summary>
    /// <param name="calculationRunId">Run.</param>
    /// <param name="periodKey">Period (step partition).</param>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance of the row; steps without an instance (pre-D-401) are also taken.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="max">Step ceiling; one more is read so that it is known whether it was truncated.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Steps with an unpacked <c>TraceJson</c>; empty — no steps (tracing is off or the row has no steps).</returns>
    public Task<IReadOnlyList<CalculationStepRecord>> ReadRowStepsAsync(
        long calculationRunId, int periodKey, long documentId, long tableInstanceId, string rowKey, int max,
        CancellationToken ct);

    /// <summary>Run profiles (<c>ModulesProfileJson</c>) by identifiers — in one query.</summary>
    /// <param name="calculationRunIds">Runs.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Run → profile; a run that does not exist (purged) is absent from the dictionary.</returns>
    public Task<IReadOnlyDictionary<long, string?>> ReadRunProfilesAsync(
        IReadOnlyCollection<long> calculationRunIds, CancellationToken ct);
}

/// <summary>One written trace step.</summary>
/// <param name="Id">Step identifier.</param>
/// <param name="StepOrder">Step order within the row.</param>
/// <param name="StepCode">Step code (formula or output).</param>
/// <param name="Expression">Expression as the engine saw it (truncated to 2000).</param>
/// <param name="Value">Value; <c>null</c> — the step gave no number.</param>
/// <param name="TraceJson">Detail (<c>TraceJson</c> v1 or a bare error code), unpacked.</param>
/// <param name="Masked">Reason for masking to zero (<c>H-24d-1</c>); <c>None</c> — none.</param>
/// <param name="SubstanceEntryId">Step substance.</param>
public sealed record CalculationStepRecord(
    long Id,
    int StepOrder,
    string StepCode,
    string? Expression,
    decimal? Value,
    string? TraceJson,
    Domain.Enums.MaskedZeroReason Masked,
    long? SubstanceEntryId);
