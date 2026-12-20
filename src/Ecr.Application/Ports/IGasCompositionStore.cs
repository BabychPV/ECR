// src/Ecr.Application/Ports/IGasCompositionStore.cs
using Ecr.Application.GasComposition;

namespace Ecr.Application.Ports;

/// <summary>Gas composition reference lists and field Ids that the "Gas composition" page reads and writes.</summary>
/// <param name="Stream">Streams (<c>STREAM</c>).</param>
/// <param name="Case">Case versions (<c>STREAM_CASE</c>, temporal).</param>
/// <param name="Composition">Composition rows (<c>GAS_COMPOSITION</c>).</param>
/// <param name="Component">Components (<c>COMPONENT</c>).</param>
public sealed record GasRegistryIds(int Stream, int Case, int Composition, int Component)
{
    /// <summary>All four Ids.</summary>
    public IReadOnlyList<int> All => [Stream, Case, Composition, Component];
}

/// <summary>Stream as the page sees it.</summary>
/// <param name="Id">Record <c>STREAM</c>.</param>
/// <param name="StreamId">Stream Id (FLERT <c>FlaringStream.ID</c>; PI events refer to it).</param>
/// <param name="Number">Number.</param>
/// <param name="Name">Name.</param>
/// <param name="IsOnshore">Onshore.</param>
/// <param name="IsSour">Sour.</param>
/// <param name="IsHmb">HMB stream.</param>
/// <param name="HmbDoc">HMB document.</param>
/// <param name="Group">Group.</param>
/// <param name="Hidden">Hidden in lists.</param>
public sealed record GasStreamRecord(
    long Id, int StreamId, string? Number, string? Name, bool IsOnshore, bool IsSour, bool IsHmb, string? HmbDoc, int? Group, bool Hidden);

/// <summary>Case version with all values.</summary>
/// <param name="Id">Record <c>STREAM_CASE</c>.</param>
/// <param name="Code">Record code.</param>
/// <param name="StreamEntryId">Stream.</param>
/// <param name="CaseName">Case name.</param>
/// <param name="ValidFrom">Start of validity.</param>
/// <param name="ValidTo">End, exclusive; <c>null</c> — in effect.</param>
/// <param name="TemperatureC">Temperature.</param>
/// <param name="DensityOp">Density.</param>
/// <param name="MwHysys">Molar mass.</param>
/// <param name="Z">Compressibility.</param>
/// <param name="RuleParse">FLERT rule.</param>
/// <param name="LegacyTypeId">FLERT case Id.</param>
/// <param name="LegacyCompositionId">FLERT composition Id.</param>
/// <param name="FlertAliases">Values of FLERT's long duplicate columns that diverged from the short code.</param>
/// <param name="Rows">Composition rows, including disabled ones (for re-enabling).</param>
public sealed record GasVersionRecord(
    long Id,
    string Code,
    long StreamEntryId,
    string CaseName,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    decimal? TemperatureC,
    decimal? DensityOp,
    decimal? MwHysys,
    decimal? Z,
    string? RuleParse,
    int? LegacyTypeId,
    int? LegacyCompositionId,
    string? FlertAliases,
    IReadOnlyList<GasRowRecord> Rows)
{
    /// <summary>Timeline slot (an empty start is considered the earliest).</summary>
    public GasVersionSlot Slot => new(Id, ValidFrom ?? DateOnly.MinValue, ValidTo);

    /// <summary>Enabled composition rows.</summary>
    public IEnumerable<GasRowRecord> ActiveRows => Rows.Where(r => r.IsActive);
}

/// <summary>Version composition row.</summary>
/// <param name="Id">Record <c>GAS_COMPOSITION</c>.</param>
/// <param name="Code">Record code.</param>
/// <param name="Component">Component code.</param>
/// <param name="MolPct">Mol %.</param>
/// <param name="IsActive">Enabled.</param>
public sealed record GasRowRecord(long Id, string Code, string Component, decimal MolPct, bool IsActive);

/// <summary>Component of the <c>COMPONENT</c> reference list.</summary>
/// <param name="Id">Record.</param>
/// <param name="Code">Code.</param>
/// <param name="Names">Record name per language, without values equal to the code (those are not a name, but an import placeholder).</param>
/// <param name="Formula">Chemical formula.</param>
/// <param name="Mw">Molar mass, g/mol.</param>
/// <param name="Ordinal">Order.</param>
/// <param name="Group">Group from the reference list's <c>GROUP</c> field (✎ no-hardcode-templates PR7); <c>null</c> — not set.</param>
public sealed record GasComponentRecord(
    long Id, string Code, IReadOnlyDictionary<string, string> Names, string? Formula, decimal? Mw, int Ordinal, string? Group = null);

/// <summary>Reading the gas composition for the "Gas composition" page (D-NEW).</summary>
public interface IGasCompositionStore
{
    /// <summary>Reference list Ids and their codes; <c>null</c> — the reference lists do not exist yet (nothing imported or created).</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<GasRegistryIds?> FindRegistriesAsync(CancellationToken ct);

    /// <summary>Live streams.</summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasStreamRecord>> ListStreamsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>Live case versions: all or of one stream; with composition rows.</summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="streamEntryId">Stream; <c>null</c> — all (without composition rows, only Σ in <see cref="GasVersionRecord.Rows"/>).</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasVersionRecord>> ListVersionsAsync(GasRegistryIds ids, long? streamEntryId, CancellationToken ct);

    /// <summary>Components.</summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasComponentRecord>> ListComponentsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>
    /// Locked periods: the current run of a methodology that reads at least one of the composition reference lists (<c>cfg.RegistryUse</c>), in a
    /// closed period or on an approved sheet.
    /// </summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasLockedPeriod>> ListLockedPeriodsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>
    /// ✎ C4(a)/D4 (REVIEW-sg-flaring): the same for arbitrary reference lists (<c>LP_SOUR_SPLIT</c>, <c>TOX_GAS_STREAM</c>,
    /// <c>FLARE_LOCATION</c>) — the same link <c>cfg.RegistryUse.SourceId = CalculationResult.MethodologyVersionId</c>;
    /// the window of each period — from <c>doc.Period.PeriodStart/PeriodEnd</c>.
    /// </summary>
    /// <param name="registryDefIds">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasLockedPeriod>> ListLockedPeriodsAsync(IReadOnlyCollection<int> registryDefIds, CancellationToken ct);

    /// <summary>Years with open/grace dependent documents for each gas composition reference list.</summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListDependentYearsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>Largest stream Id among ALL records (including deleted): an Id is not reused.</summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int> MaxStreamIdAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>All record codes of a reference list (including deleted): a code of a deleted one stays taken.</summary>
    /// <param name="registryDefId">Reference list.</param>
    /// <param name="prefix">Code prefix.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<string>> ListCodesAsync(int registryDefId, string prefix, CancellationToken ct);
}

/// <summary>Creating the gas composition reference lists (owner — ECR, <c>Local</c>), if they do not exist yet.</summary>
public interface IGasCompositionProvisioning
{
    /// <summary>Creates missing reference lists and components; checks existing ones; switches an <c>External</c> mirror to <c>Local</c>.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<GasRegistryIds> EnsureAsync(CancellationToken ct);
}
