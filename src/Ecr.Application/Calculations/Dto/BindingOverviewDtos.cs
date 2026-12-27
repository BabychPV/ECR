// src/Ecr.Application/Calculations/Dto/BindingOverviewDtos.cs
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations.Dto;

/// <summary>How a binding, or a result without one, compares with what the program connects by itself.</summary>
public enum BindingState
{
    /// <summary>Exactly what the publication of the script creates.</summary>
    Automatic,

    /// <summary>The column, its table or its sheet was removed from the template.</summary>
    ColumnDeleted,

    /// <summary>The script has no such output any more.</summary>
    OutputMissing,

    /// <summary>No column of the table takes the output (no binding).</summary>
    OutputWithoutColumn,

    /// <summary>A column for the output exists, but nothing connects them (no binding).</summary>
    NotConnected,

    /// <summary>The template links the output for some months, but not for this one (no binding).</summary>
    MonthNotLinked,

    /// <summary>The result and the column are in units of different dimensions: the number in the column is not in the unit of the column.</summary>
    OtherUnit,

    /// <summary>Columns of one table take the result in different units: one number is stored, so it is not in the unit of every column.</summary>
    SeveralUnits,

    /// <summary>Switched off by a person.</summary>
    SwitchedOff,

    /// <summary>Only the rows that meet a condition.</summary>
    Condition,

    /// <summary>The script does not name the table.</summary>
    OtherTable,

    /// <summary>The column is calculated by a formula of the table.</summary>
    FormulaColumn,

    /// <summary>The column has another name than the output.</summary>
    OtherName,

    /// <summary>The methodology has no script to compare with.</summary>
    NotCompared,
}

/// <summary>Bindings of a methodology in short: what is automatic, and only what is not in detail.</summary>
/// <param name="ScriptVersion">Script version the bindings are compared with; null when the methodology has none.</param>
/// <param name="Total">All bindings of the methodology.</param>
/// <param name="TemplateVersions">Template versions, the current ones first, then the newest.</param>
public sealed record BindingSummaryDto(
    string? ScriptVersion, int Total, IReadOnlyList<BindingTemplateVersionDto> TemplateVersions);

/// <summary>Bindings of a methodology in one template version.</summary>
/// <param name="TemplateVersionId">Template version.</param>
/// <param name="TemplateCode">Template code.</param>
/// <param name="TemplateNameL10n">Template name.</param>
/// <param name="Version">Version number.</param>
/// <param name="Status">Status of the version.</param>
/// <param name="IsCurrent">The version published last.</param>
/// <param name="Automatic">What the program connected by itself.</param>
/// <param name="Issues">Exceptions and problems, equal ones of several tables as one.</param>
public sealed record BindingTemplateVersionDto(
    int TemplateVersionId,
    string TemplateCode,
    LocalizedText TemplateNameL10n,
    string Version,
    TemplateVersionStatus Status,
    bool IsCurrent,
    BindingCountsDto Automatic,
    IReadOnlyList<BindingIssueDto> Issues);

/// <summary>Size of a group of bindings.</summary>
/// <param name="Tables">Tables.</param>
/// <param name="Outputs">Outputs.</param>
/// <param name="Pairs">Pairs of a table and an output; fewer than tables times outputs when not every table has every output.</param>
/// <param name="Columns">Columns.</param>
public sealed record BindingCountsDto(int Tables, int Outputs, int Pairs, int Columns);

/// <summary>An exception or a problem of one kind.</summary>
/// <param name="State">Kind.</param>
/// <param name="TableCodes">Codes of the first tables; empty when the script names no table.</param>
/// <param name="OutputCodes">The first outputs.</param>
/// <param name="Counts">Full counts.</param>
/// <param name="Months">Months (1 to 12) without a link; empty for the other kinds.</param>
public sealed record BindingIssueDto(
    BindingState State,
    IReadOnlyList<string> TableCodes,
    IReadOnlyList<string> OutputCodes,
    BindingCountsDto Counts,
    IReadOnlyList<int> Months);

/// <summary>A binding in the full list.</summary>
/// <param name="Binding">Binding.</param>
/// <param name="State">Kind.</param>
/// <param name="TemplateCode">Template code.</param>
/// <param name="TemplateVersion">Template version number.</param>
/// <param name="IsCurrentVersion">The template version published last.</param>
public sealed record BindingRowDto(
    CalculationBindingDto Binding, BindingState State, string TemplateCode, string TemplateVersion, bool IsCurrentVersion);
