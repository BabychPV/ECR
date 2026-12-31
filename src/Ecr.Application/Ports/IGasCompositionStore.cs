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

/// <summary>The registries of gas composition and the check of the sum of the components.</summary>
/// <param name="Ids">Registries.</param>
/// <param name="SumCheck">Check of the sum.</param>
/// <param name="CompositionCode">Code of the registry of composition rows.</param>
public sealed record GasRegistriesWithSumCheck(GasRegistryIds Ids, GasSumCheckDto SumCheck, string CompositionCode);

/// <summary>What a person knows a version of a composition by.</summary>
/// <param name="CaseEntryId">Entry of the registry of cases.</param>
/// <param name="Stream">Name of the stream; <c>null</c> - it has none.</param>
/// <param name="Case">Name of the case, else its code.</param>
/// <param name="ValidFrom">First day of the version; <c>null</c> - no limit.</param>
public sealed record GasCaseName(long CaseEntryId, string? Stream, string Case, DateOnly? ValidFrom);

/// <summary>Потік, як його бачить сторінка.</summary>
/// <param name="Id">Запис <c>STREAM</c>.</param>
/// <param name="StreamId">Id потоку (FLERT <c>FlaringStream.ID</c>; на нього посилаються події PI).</param>
/// <param name="Number">Номер.</param>
/// <param name="Name">Назва.</param>
/// <param name="IsOnshore">Суша.</param>
/// <param name="IsSour">Кислий.</param>
/// <param name="IsHmb">Потік HMB.</param>
/// <param name="HmbDoc">Документ HMB.</param>
/// <param name="Group">Група.</param>
/// <param name="Hidden">Прихований у списках.</param>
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

/// <summary>Рядок складу версії.</summary>
/// <param name="Id">Запис <c>GAS_COMPOSITION</c>.</param>
/// <param name="Code">Код запису.</param>
/// <param name="Component">Код компонента.</param>
/// <param name="MolPct">Мол.%.</param>
/// <param name="IsActive">Увімкнений.</param>
public sealed record GasRowRecord(long Id, string Code, string Component, decimal MolPct, bool IsActive);

/// <summary>Компонент довідника <c>COMPONENT</c>.</summary>
/// <param name="Id">Запис.</param>
/// <param name="Code">Код.</param>
/// <param name="Names">Назва запису за мовами, без значень, рівних коду (такі — не назва, а заглушка імпорту).</param>
/// <param name="Formula">Хімічна формула.</param>
/// <param name="Mw">Молярна маса, г/моль.</param>
/// <param name="Ordinal">Порядок.</param>
/// <param name="Group">Група з поля <c>GROUP</c> довідника (✎ no-hardcode-templates PR7); <c>null</c> — не задано.</param>
public sealed record GasComponentRecord(
    long Id, string Code, IReadOnlyDictionary<string, string> Names, string? Formula, decimal? Mw, int Ordinal, string? Group = null);

/// <summary>State of one or several registry entries: it differs after any change of them or of their values.</summary>
/// <param name="Items">Number of rows, so that one that is gone is noticed.</param>
/// <param name="Last">The newest number the database gave to one of them.</param>
public readonly record struct GasMark(long Items, long Last)
{
    /// <summary>The version a client sends back; it says nothing by itself.</summary>
    public string Text => $"{Items.ToString(System.Globalization.CultureInfo.InvariantCulture)}.{Last.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>State of both together.</summary>
    /// <param name="a">One.</param>
    /// <param name="b">The other.</param>
    public static GasMark operator +(GasMark a, GasMark b) => new(a.Items + b.Items, Math.Max(a.Last, b.Last));
}

/// <summary>States of a stream and of its composition versions (F418).</summary>
/// <param name="Stream">Attributes of the stream.</param>
/// <param name="Versions">Composition versions with their rows, by entry.</param>
public sealed record GasStreamMarks(GasMark Stream, IReadOnlyDictionary<long, GasMark> Versions)
{
    /// <summary>The stream with everything below it.</summary>
    public GasMark Content => Versions.Values.Aggregate(Stream, (sum, mark) => sum + mark);

    /// <summary>These versions together.</summary>
    /// <param name="versionIds">Entries.</param>
    public GasMark Of(IEnumerable<long> versionIds) => versionIds.Aggregate(default(GasMark), (sum, id) => sum + Versions.GetValueOrDefault(id));
}

/// <summary>Reading the gas composition for the "Gas composition" page (D-610).</summary>
public interface IGasCompositionStore
{
    /// <summary>Id довідників і їхні коди; <c>null</c> — довідників ще немає (нічого не імпортовано й не створено).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<GasRegistryIds?> FindRegistriesAsync(CancellationToken ct);

    /// <summary>
    /// The same together with the check of the sum that the registry of cases describes, in the same one command; <c>null</c> - the registries
    /// are not there yet.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    public Task<GasRegistriesWithSumCheck?> FindRegistriesWithSumCheckAsync(CancellationToken ct);

    /// <summary>Names of versions of compositions, in one command. An entry that is not a case has no name here.</summary>
    /// <param name="caseEntryIds">Entries of the registry of cases.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasCaseName>> ListCaseNamesAsync(IReadOnlyCollection<long> caseEntryIds, CancellationToken ct);

    /// <summary>Живі потоки.</summary>
    /// <param name="ids">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<GasStreamRecord>> ListStreamsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>Живі версії кейсів: усі або одного потоку; з рядками складу.</summary>
    /// <param name="ids">Довідники.</param>
    /// <param name="streamEntryId">Потік; <c>null</c> — усі (без рядків складу, лише Σ у <see cref="GasVersionRecord.Rows"/>).</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<GasVersionRecord>> ListVersionsAsync(GasRegistryIds ids, long? streamEntryId, CancellationToken ct);

    /// <summary>States of a stream and its versions, one command of one moment. Read before the values: a change between the two is then noticed.</summary>
    /// <param name="ids">Registries.</param>
    /// <param name="streamEntryId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<GasStreamMarks> ReadMarksAsync(GasRegistryIds ids, long streamEntryId, CancellationToken ct);

    /// <summary>The stream of a composition version; <c>null</c> - there is no such version.</summary>
    /// <param name="ids">Registries.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<long?> FindStreamOfVersionAsync(GasRegistryIds ids, long versionId, CancellationToken ct);

    /// <summary>Компоненти.</summary>
    /// <param name="ids">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<GasComponentRecord>> ListComponentsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>
    /// Замкнені періоди: актуальний прогін методології, що читає хоч один із довідників складу (<c>cfg.RegistryUse</c>), у
    /// закритому періоді або на затвердженому аркуші. Only uses named in a formula or a script: a component in a substance list or a
    /// row activity filter reads no composition value, so it locks nothing.
    /// </summary>
    /// <param name="ids">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<GasLockedPeriod>> ListLockedPeriodsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>
    /// ✎ C4(a)/D4 (REVIEW-sg-flaring): the same for arbitrary reference lists (<c>LP_SOUR_SPLIT</c>, <c>TOX_GAS_STREAM</c>,
    /// <c>FLARE_LOCATION</c>) — the same link <c>cfg.RegistryUse.SourceId = CalculationResult.MethodologyVersionId</c>;
    /// the window of each period — from <c>doc.Period.PeriodStart/PeriodEnd</c>.
    /// </summary>
    /// <param name="registryDefIds">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<GasLockedPeriod>> ListLockedPeriodsAsync(IReadOnlyCollection<int> registryDefIds, CancellationToken ct);

    /// <summary>
    /// Waits until no sheet that reads the reference lists is being approved in a month of the given dates and no such month is being closed,
    /// and lets neither begin until the current transaction ends. Before <see cref="ListLockedPeriodsAsync(GasRegistryIds, CancellationToken)"/> in the
    /// transaction of a change: an approval that is not committed yet is not among the locked months, and would keep a number of the
    /// composition that is no longer there.
    /// </summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="from">First day the change touches.</param>
    /// <param name="to">The day after the last one; <c>null</c> - without an end.</param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="Ecr.Application.Errors.ConcurrencyConflictException">
    /// <c>409 ECR-DOC-4091</c>, <see cref="GasCompositionRules.BeingApprovedKey"/>: the approval has not ended in time.
    /// </exception>
    public Task WaitForApprovalsAsync(GasRegistryIds ids, DateOnly from, DateOnly? to, CancellationToken ct);

    /// <summary>The same for other reference lists (the lists of the flares).</summary>
    /// <param name="registryDefIds">Reference lists.</param>
    /// <param name="from">First day the change touches.</param>
    /// <param name="to">The day after the last one; <c>null</c> - without an end.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="atMost">A shorter wait than the usual one, for a caller that already holds rows others need; <c>null</c> - the usual one.</param>
    /// <exception cref="Ecr.Application.Errors.ConcurrencyConflictException">The approval has not ended in time.</exception>
    public Task WaitForApprovalsAsync(
        IReadOnlyCollection<int> registryDefIds, DateOnly from, DateOnly? to, CancellationToken ct, TimeSpan? atMost = null);

    /// <summary>Роки з відкритими/пільговими залежними документами для кожного довідника складу (only named uses, as above).</summary>
    /// <param name="ids">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListDependentYearsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>
    /// The documents behind <see cref="ListDependentYearsAsync"/>: their open and grace months whose current run used a methodology that
    /// reads one of the reference lists, or that have a table with a template formula that reads it. One command.
    /// </summary>
    /// <param name="ids">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<GasDependentDocument>> ListDependentDocumentsAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>Найбільший Id потоку серед УСІХ записів (зокрема видалених): Id не перевикористовується.</summary>
    /// <param name="ids">Довідники.</param>
    /// <param name="ct">Скасування.</param>
    public Task<int> MaxStreamIdAsync(GasRegistryIds ids, CancellationToken ct);

    /// <summary>All record codes of a reference list (including deleted): a code of a deleted one stays taken.</summary>
    /// <param name="registryDefId">Reference list.</param>
    /// <param name="prefix">Code prefix.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<string>> ListCodesAsync(int registryDefId, string prefix, CancellationToken ct);
}

/// <summary>A month of a document that depends on a reference list of the gas composition.</summary>
/// <param name="RegistryDefId">Reference list.</param>
/// <param name="ProjectId">Project of the document.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Month.</param>
public sealed record GasDependentDocument(int RegistryDefId, int ProjectId, long DocumentId, int PeriodKey);

/// <summary>Creating the gas composition reference lists (owner — ECR, <c>Local</c>), if they do not exist yet.</summary>
public interface IGasCompositionProvisioning
{
    /// <summary>Creates missing reference lists and components; checks existing ones; switches an <c>External</c> mirror to <c>Local</c>.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task<GasRegistryIds> EnsureAsync(CancellationToken ct);
}
