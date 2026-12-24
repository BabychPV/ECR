// src/Ecr.Application/Ports/ITemplateConnectionStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// fx-publish-connects-columns: what the publication of a template version needs to connect its result columns to the published
/// methodologies. Every read is one command (two for the tables), whatever the number of columns, methodologies and documents.
/// </summary>
public interface ITemplateConnectionStore
{
    /// <summary>
    /// Calculated columns of the version that nothing fills: no active binding and no formula of the table. By sheet, table and column.
    /// </summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<UnconnectedColumn>> ListUnconnectedColumnsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>The tables of the version in the form the rule of automatic bindings reads, whatever the status of the version.</summary>
    /// <param name="columns">Columns of the version (<see cref="ListUnconnectedColumnsAsync"/>): their tables are read.</param>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<LiveTable>> ListTablesAsync(
        IReadOnlyList<UnconnectedColumn> columns, int templateVersionId, CancellationToken ct);

    /// <summary>Published and withdrawn versions of the active methodologies that are not libraries, without their texts.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<MethodologyVersionInfo>> ListMethodologyVersionsAsync(CancellationToken ct);

    /// <summary>
    /// Bindings that the unconnected columns of the version had in earlier versions of the template: the column with the same codes of
    /// sheet, table and column.
    /// </summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<EarlierColumnBinding>> ListEarlierBindingsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Years of documents with a month that runs on the version. The version of a month is the one of its period, not the one the project
    /// uses now: older months stay on their version when the project moves on. A draft usually has none.
    /// </summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<DocumentYear>> ListDocumentYearsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Code of the template of a version: a script may name a table together with it.</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<string> FindTemplateCodeAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Saves new links instead of the ones the columns have; links of other columns stay as they are.</summary>
    /// <param name="columnDefIds">Columns that lose their links.</param>
    /// <param name="chosen">New links; the first link of a column is the one the form shows.</param>
    /// <param name="kept">Links that come after them.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task ReplaceColumnLinksAsync(
        IReadOnlyCollection<int> columnDefIds, IReadOnlyList<MonthInputAlias> chosen, IReadOnlyList<MonthInputAlias> kept, CancellationToken ct);

    /// <summary>All bindings of the columns, the switched off ones too; tracked.</summary>
    /// <param name="columnDefIds">Columns.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ColumnBinding>> ListColumnBindingsAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct);

    /// <summary>Removes bindings of a draft at once, in the transaction of the caller.</summary>
    /// <param name="bindings">Bindings of <see cref="ListColumnBindingsAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task RemoveBindingsAsync(IReadOnlyCollection<CalculationBinding> bindings, CancellationToken ct);
}

/// <summary>A binding of a column with the name of its methodology.</summary>
/// <param name="Binding">Binding.</param>
/// <param name="MethodologyNameL10n">Methodology name.</param>
public sealed record ColumnBinding(CalculationBinding Binding, LocalizedText MethodologyNameL10n);

/// <summary>A year of a document.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="Year">Year.</param>
public readonly record struct DocumentYear(long DocumentId, int Year);

/// <summary>A calculated column without a source.</summary>
/// <param name="TemplateId">Template.</param>
/// <param name="TemplateCode">Template code.</param>
/// <param name="Layout">Layout of the version.</param>
/// <param name="SheetNameL10n">Sheet name.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="TableCode">Table code.</param>
/// <param name="TableNameL10n">Table name.</param>
/// <param name="LayoutKind">Layout of the table.</param>
/// <param name="IsRepeatedTable">
/// An earlier table of the version has the same code: a script that names the code calculates that one (<c>ScriptEnvironmentChecker</c>).
/// </param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="ColumnNameL10n">Column name.</param>
/// <param name="IsMonthColumn">The column belongs to a month.</param>
/// <param name="HasSwitchedOffBinding">Somebody has switched a binding of the column off.</param>
public sealed record UnconnectedColumn(
    int TemplateId,
    string TemplateCode,
    TemplateLayout Layout,
    LocalizedText SheetNameL10n,
    int TableDefId,
    string TableCode,
    LocalizedText TableNameL10n,
    TableLayoutKind LayoutKind,
    bool IsRepeatedTable,
    int ColumnDefId,
    LocalizedText ColumnNameL10n,
    bool IsMonthColumn,
    bool HasSwitchedOffBinding);

/// <summary>A published or withdrawn methodology version without its text.</summary>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Code">Methodology code.</param>
/// <param name="NameL10n">Methodology name.</param>
/// <param name="VersionId">Version.</param>
/// <param name="Version">Version number.</param>
/// <param name="EffectiveFrom">First day it is in force.</param>
/// <param name="Status">Status.</param>
/// <param name="Engine">Engine.</param>
/// <param name="Level">Level.</param>
public sealed record MethodologyVersionInfo(
    int MethodologyId,
    string Code,
    LocalizedText NameL10n,
    int VersionId,
    string Version,
    DateOnly? EffectiveFrom,
    TemplateVersionStatus Status,
    MethodologyEngine Engine,
    CalculationLevel Level);

/// <summary>A binding of the same column in an earlier template version.</summary>
/// <param name="ColumnDefId">The column of the version that is asked about.</param>
/// <param name="TemplateVersionId">The earlier version.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="MatchJson">Row condition.</param>
/// <param name="IsActive">Switched on.</param>
/// <param name="IsRenamed">The template links the column to another name now than in the earlier version.</param>
public sealed record EarlierColumnBinding(
    int ColumnDefId, int TemplateVersionId, int MethodologyId, string OutputCode, string MatchJson, bool IsActive, bool IsRenamed = false);
