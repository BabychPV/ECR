// src/Ecr.Application/Templates/Dto/TemplateConnectionsDto.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Dto;

/// <summary>Why a result column is not connected by the publication of a template version.</summary>
public enum UnconnectedReason
{
    /// <summary>No published methodology gives this column a result.</summary>
    NoResult,

    /// <summary>More than one published result fits: a person has to choose.</summary>
    SeveralResults,

    /// <summary>A binding of the column was switched off by a person.</summary>
    SwitchedOff,

    /// <summary>In an earlier version a person bound the column in another way (a condition, another result, switched off).</summary>
    ChangedByPerson,

    /// <summary>The script names the table without its template, and several templates have such a table.</summary>
    SeveralTemplates,

    /// <summary>A result belongs to a month, but the column has one value for the whole year.</summary>
    YearColumn,

    /// <summary>The documents would read their own results.</summary>
    Cycle,

    /// <summary>The result and the column are in units of different dimensions.</summary>
    OtherUnit,

    /// <summary>Columns of the table take the same result in different units, and only one number is stored for a row.</summary>
    SeveralUnits,
}

/// <summary>What the publication of a template version connects by itself, before the press and after it.</summary>
/// <param name="ConnectedColumns">Columns connected to a methodology.</param>
/// <param name="LeftColumns">Result columns that stay empty.</param>
/// <param name="Connected">The connected columns by table and methodology.</param>
/// <param name="Left">The columns that stay empty by table and reason.</param>
/// <param name="MixedUnits">Formulas that combine amounts of rows with different units.</param>
public sealed record TemplateConnectionsDto(
    int ConnectedColumns, int LeftColumns, IReadOnlyList<ConnectedColumnsDto> Connected, IReadOnlyList<LeftColumnsDto> Left,
    IReadOnlyList<MixedUnitsDto> MixedUnits);

/// <summary>Formulas of one table that combine amounts of rows with different units.</summary>
/// <param name="SheetNameL10n">Sheet name.</param>
/// <param name="TableNameL10n">Table name.</param>
/// <param name="NamesL10n">Columns of the first formulas; for a formula of a whole row, the row.</param>
/// <param name="Formulas">Number of formulas.</param>
/// <param name="UnitsL10n">The units the template gives; empty when each row gets its unit in the document.</param>
/// <param name="ChosenInRows">A person chooses the unit in each row, so it may be any.</param>
public sealed record MixedUnitsDto(
    LocalizedText SheetNameL10n,
    LocalizedText TableNameL10n,
    IReadOnlyList<LocalizedText> NamesL10n,
    int Formulas,
    IReadOnlyList<LocalizedText> UnitsL10n,
    bool ChosenInRows);

/// <summary>Columns of one table connected to one methodology.</summary>
/// <param name="SheetNameL10n">Sheet name.</param>
/// <param name="TableNameL10n">Table name.</param>
/// <param name="MethodologyNameL10n">Methodology name.</param>
/// <param name="Columns">Number of columns.</param>
public sealed record ConnectedColumnsDto(
    LocalizedText SheetNameL10n, LocalizedText TableNameL10n, LocalizedText MethodologyNameL10n, int Columns);

/// <summary>Columns of one table that stay empty for one reason.</summary>
/// <param name="Reason">Reason.</param>
/// <param name="SheetNameL10n">Sheet name.</param>
/// <param name="TableNameL10n">Table name.</param>
/// <param name="ColumnNamesL10n">Names of the first columns.</param>
/// <param name="Columns">Number of columns.</param>
/// <param name="Methodologies">Names of the methodologies the reason is about; empty when there are none.</param>
public sealed record LeftColumnsDto(
    UnconnectedReason Reason,
    LocalizedText SheetNameL10n,
    LocalizedText TableNameL10n,
    IReadOnlyList<LocalizedText> ColumnNamesL10n,
    int Columns,
    IReadOnlyList<LocalizedText> Methodologies);
