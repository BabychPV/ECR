// src/Ecr.Application/Templates/Dto/TableResultsDto.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Dto;

/// <summary>Which results of methodologies the month columns of a table show, and which ones can be chosen.</summary>
/// <param name="CanChoose">The version and the table have their months in columns: only there a column can be given a result.</param>
/// <param name="Available">Results of the published methodologies that calculate the table.</param>
/// <param name="Columns">Calculated month columns of the table.</param>
public sealed record TableResultsDto(
    bool CanChoose, IReadOnlyList<AvailableResultDto> Available, IReadOnlyList<ColumnShownResultDto> Columns);

/// <summary>A result of a published methodology.</summary>
/// <param name="Result">Name of the result in the script.</param>
/// <param name="UnitCode">Unit.</param>
/// <param name="MethodologyNameL10n">Methodology name.</param>
public sealed record AvailableResultDto(string Result, string UnitCode, LocalizedText MethodologyNameL10n);

/// <summary>The result a month column shows.</summary>
/// <param name="ColumnCode">Column.</param>
/// <param name="ColumnNameL10n">Column name.</param>
/// <param name="MonthNumber">Month 1..12.</param>
/// <param name="HeaderGroupId">Group of the column header.</param>
/// <param name="HeaderGroupNameL10n">Name of the group.</param>
/// <param name="Result">Name of the result; <c>null</c> - none.</param>
/// <param name="IsChosen"><c>true</c> - chosen by the author; <c>false</c> - the code of the column gives it.</param>
public sealed record ColumnShownResultDto(
    string ColumnCode,
    LocalizedText ColumnNameL10n,
    int MonthNumber,
    int? HeaderGroupId,
    LocalizedText? HeaderGroupNameL10n,
    string? Result,
    bool IsChosen);
