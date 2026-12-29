using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// What the retirement of a registry field has to know about its readers. The number of commands of every method does not depend
/// on entries or templates.
/// </summary>
public interface IRegistryFieldReaderStore
{
    /// <summary>Formulas and validation rules of these template versions whose text reads a registry field.</summary>
    /// <param name="versions">Versions, each with what is added to the name of its reader (the months).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<TemplateReaderText>> ListTemplateReadersAsync(
        IReadOnlyDictionary<int, string> versions, CancellationToken ct);

    /// <summary>Lookup columns and header fields of template versions; a header field has the resolver's header code.</summary>
    /// <param name="templateVersionIds">Versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ILookup<int, LookupColumn>> ListLookupColumnsAsync(IReadOnlyCollection<int> templateVersionIds, CancellationToken ct);

    /// <summary>Every published or deprecated methodology version, with what tells whether it can read a field of the registries.</summary>
    /// <param name="registryDefIds">The registry of the field and every registry that links to it, at any depth.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<MethodologyReaderVersion>> ListMethodologyVersionsAsync(
        IReadOnlyCollection<int> registryDefIds, CancellationToken ct);

    /// <summary>What script versions are compiled by and the hash of their text, without the text, in one command.</summary>
    /// <param name="methodologyVersionIds">Versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ScriptSource>> ListScriptSourcesAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct);

    /// <summary>The texts of the versions that have to be compiled, in one command.</summary>
    /// <param name="methodologyVersionIds">Versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<int, string>> ListScriptTextsAsync(
        IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct);

    /// <summary>Lookup columns of the tables these methodologies are bound to, by methodology, in one command.</summary>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ILookup<int, LookupColumn>> ListScriptLookupColumnsAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    /// <summary>What an import can resolve to now: changes when a version of a library appears or changes.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<string> LibraryStampAsync(CancellationToken ct);

    /// <summary>
    /// Recorded field paths (<c>cfg.RegistryUse</c>) of formula methodology versions and of active rules of registries.
    /// </summary>
    /// <param name="methodologyVersions">Versions that are current, each with what is added to its name.</param>
    /// <param name="templateVersions">The same for template versions (<c>DOCVALUE</c> edges).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RegistryPathUse>> ListRecordedPathUsesAsync(
        IReadOnlyDictionary<int, string> methodologyVersions, IReadOnlyDictionary<int, string> templateVersions,
        CancellationToken ct);

    /// <summary>
    /// Formulas of methodology versions and active registry rules that name the registry as a whole: by <c>REGFIND</c>, or over all records.
    /// </summary>
    /// <param name="registryDefId">Registry.</param>
    /// <param name="methodologyVersions">Current versions to look in, each with what is added to its name.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<UsageItemDto>> ListRecordedWholeUsesAsync(
        int registryDefId, IReadOnlyDictionary<int, string> methodologyVersions, CancellationToken ct);

    /// <summary>Active rules of active registries whose text calls <c>REGFIELD</c>, with the code of their registry.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<(string OwnerCode, Domain.Entities.Configuration.RegistryRuleDef Rule)>> ListFieldRulesAsync(
        CancellationToken ct);

    /// <summary>Months of documents that are not approved yet and that a recalculation can still reach.</summary>
    /// <param name="utcNow">Now.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<UnapprovedMonth>> ListUnapprovedMonthsAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// One month of one document, or with <paramref name="year"/> every month of its calendar year, with whether every sheet is
    /// approved for it. One command.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period key of the month.</param>
    /// <param name="year">All months of the year of <paramref name="periodKey"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<DocumentMonth>> ListDocumentMonthsAsync(
        long documentId, int periodKey, bool year, CancellationToken ct);

    /// <summary>
    /// The days on which some edition of some library starts (published or deprecated): an importer can change what it reads on
    /// each of them.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<DateOnly>> ListLibraryDatesAsync(CancellationToken ct);

    /// <summary>
    /// Published and deprecated versions whose script or formulas import the methodology, directly or through other libraries, in one command.
    /// </summary>
    /// <param name="libraryMethodologyId">Library.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlySet<int>> ListImporterVersionsAsync(int libraryMethodologyId, CancellationToken ct);

    /// <summary>What every published or deprecated version imports: methodologies by version, in one command.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<ILookup<int, int>> ListImportsAsync(CancellationToken ct);

    /// <summary>The formulas of methodology versions; one command for each thousand versions.</summary>
    /// <param name="methodologyVersionIds">Versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<FormulaText>> ListFormulaTextsAsync(IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct);

    /// <summary>Methodologies with a binding to a table of these template versions.</summary>
    /// <param name="templateVersionIds">Versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlySet<int>> ListBoundMethodologiesAsync(IReadOnlyCollection<int> templateVersionIds, CancellationToken ct);

    /// <summary>
    /// The names a person knows these readers by, outermost first: sheet, table and column of a formula; sheet and table of a
    /// validation rule; the methodology of a version. No codes.
    /// </summary>
    /// <param name="formulaIds">Formulas.</param>
    /// <param name="ruleIds">Validation rules.</param>
    /// <param name="methodologyVersionIds">Methodology versions.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<(string Kind, int Id), IReadOnlyList<LocalizedText>>> ListReaderNamesAsync(
        IReadOnlyCollection<int> formulaIds, IReadOnlyCollection<int> ruleIds, IReadOnlyCollection<int> methodologyVersionIds,
        CancellationToken ct);

    /// <summary>
    /// Template versions that these months are calculated with, whatever their status, and the newest published version of each
    /// template: version id to the periods (none for a version that only is the newest).
    /// </summary>
    /// <param name="months">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<KindedPeriod>>> ListCurrentTemplateVersionsAsync(
        IReadOnlyCollection<UnapprovedMonth> months, CancellationToken ct);

    /// <summary>Active calculation streams whose permit rules name the field of their permit header.</summary>
    /// <param name="registryDefId">Registry of the field.</param>
    /// <param name="fieldCode">Field.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<UsageItemDto>> ListPermitRuleReadersAsync(int registryDefId, string fieldCode, CancellationToken ct);

    /// <summary>
    /// Active bindings of these template versions that put the field of a permit table on a sheet: a renewed permit takes its
    /// cells from that field.
    /// </summary>
    /// <param name="registryDefId">Registry of the field.</param>
    /// <param name="fieldCode">Field.</param>
    /// <param name="versions">Versions, each with what is added to the name of its reader (the months).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<UsageItemDto>> ListPermitBindingReadersAsync(
        int registryDefId, string fieldCode, IReadOnlyDictionary<int, string> versions, CancellationToken ct);

    /// <summary>What the active bindings of one template version read: the publication of the version asks.</summary>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<PermitBindingRead>> ListPermitBindingReadsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Published report data sets that take the field from the view of its registry. They are named, they don't refuse.
    /// </summary>
    /// <param name="registryCode">Registry.</param>
    /// <param name="fieldCode">Field.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<UsageItemDto>> ListReportDatasetUsesAsync(string registryCode, string fieldCode, CancellationToken ct);

    /// <summary>
    /// The refusal key when the program itself writes the field, by its name, into the registry of this system role (a load, an
    /// import, a setup of its own); <c>null</c> - it doesn't.
    /// </summary>
    /// <param name="registryRole">System role of the registry.</param>
    /// <param name="fieldCode">Field.</param>
    public string? ProgramWriterKey(string? registryRole, string fieldCode);

    /// <summary>Entries that hold a value of the field.</summary>
    /// <param name="registryFieldDefId">Field.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountEntriesWithValueAsync(int registryFieldDefId, CancellationToken ct);
}

/// <summary>One month of documents of a project that is not approved.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateId">Template of the document; <c>null</c> - the main template of the project.</param>
/// <param name="PeriodKey">Period key.</param>
/// <param name="Start">First day of the period.</param>
/// <param name="End">Last day of the period: a document is calculated with the versions of this day. A period can be a quarter, a year or of any length.</param>
/// <param name="Kind">What the periods of the project are: 202602 is February or the second quarter.</param>
public sealed record UnapprovedMonth(
    int ProjectId, int? TemplateId, int PeriodKey, DateOnly Start, DateOnly End, PeriodKind Kind = PeriodKind.Monthly);

/// <summary>A period of a project with the kind of its periods: the periods of several projects may stand in one list.</summary>
/// <param name="PeriodKey">Key of the period.</param>
/// <param name="Kind">Kind of the periods of its project.</param>
public readonly record struct KindedPeriod(int PeriodKey, PeriodKind Kind);

/// <summary>A month of a document.</summary>
/// <param name="Month">The month.</param>
/// <param name="Approved">Every included sheet is approved for it.</param>
public sealed record DocumentMonth(UnapprovedMonth Month, bool Approved);

/// <summary>A field of a permit table that a binding puts on a sheet.</summary>
/// <param name="Reader">The place, as a person knows it.</param>
/// <param name="RegistryCode">Registry of the permit table.</param>
/// <param name="FieldCode">Field.</param>
public sealed record PermitBindingRead(string Reader, string RegistryCode, string FieldCode);

/// <summary>One recorded read of a field path.</summary>
/// <param name="RegistryDefId">Registry the path starts at.</param>
/// <param name="FieldPath">Field codes joined by dots.</param>
/// <param name="Kind">One of <c>UsageKinds</c>.</param>
/// <param name="Id">Id of the reader.</param>
/// <param name="Label">What a person knows the reader by.</param>
/// <param name="Route">Route of the client to it; <c>null</c> - no screen of its own.</param>
public sealed record RegistryPathUse(int RegistryDefId, string FieldPath, string Kind, string Id, string Label, string? Route);

/// <summary>A template expression of a current version that reads a registry field.</summary>
/// <param name="TemplateVersionId">Version.</param>
/// <param name="Kind">One of <c>UsageKinds</c>.</param>
/// <param name="Id">Id of the formula or rule.</param>
/// <param name="Expression">Its text.</param>
/// <param name="Dialect">Dialect of the text.</param>
/// <param name="Label">Template, version, sheet and table.</param>
public sealed record TemplateReaderText(
    int TemplateVersionId, string Kind, string Id, string Expression, Domain.Enums.ExpressionDialect Dialect, string Label);

/// <summary>What a script version is compiled by.</summary>
/// <param name="VersionId">Version.</param>
/// <param name="Code">Code of the methodology.</param>
/// <param name="Kind">Kind of the methodology.</param>
/// <param name="Level">Level of the version.</param>
/// <param name="NumericMode">Arithmetic of the version.</param>
/// <param name="Hash">Hash of the script stored with the version; <c>null</c> - none, the text itself has to be asked for.</param>
/// <param name="Imports">The text names an import: what it reads depends on the libraries too.</param>
public sealed record ScriptSource(
    int VersionId, string Code, Domain.Enums.MethodologyKind Kind, Domain.Enums.CalculationLevel Level,
    Domain.Enums.NumericMode NumericMode, byte[]? Hash, bool Imports);

/// <summary>A methodology version that the run can select.</summary>
/// <param name="Id">Version.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Code">Code of the methodology.</param>
/// <param name="Version">Version number.</param>
/// <param name="EffectiveFrom">First day it is used for; <c>null</c> - never selected.</param>
/// <param name="IsScript">Calculated by a script.</param>
/// <param name="MayReadField">A script that names a recorded registry and whose text can read a field.</param>
/// <param name="IsPublished">Published, not deprecated.</param>
/// <param name="IsLibrary">A version of a library: it has no months of its own.</param>
public sealed record MethodologyReaderVersion(
    int Id, int MethodologyId, string Code, string Version, DateOnly? EffectiveFrom, bool IsScript, bool MayReadField, bool IsPublished = true,
    bool IsLibrary = false);

/// <summary>A formula of a methodology version.</summary>
/// <param name="Id">Formula.</param>
/// <param name="VersionId">Its version.</param>
/// <param name="Code">Name that others read it by.</param>
/// <param name="Expression">Text.</param>
public sealed record FormulaText(int Id, int VersionId, string Code, string Expression);
