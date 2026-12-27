// src/Ecr.Application/Templates/TemplateConnectionPlan.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Templates.Dto;

namespace Ecr.Application.Templates;

/// <summary>A result that belongs to a column.</summary>
/// <param name="ColumnDefId">Column.</param>
/// <param name="TableCode">Code of its table.</param>
/// <param name="Methodology">Methodology version that gives the result.</param>
/// <param name="OutputCode">Result.</param>
/// <param name="WithTemplate">Every such script names the table together with its template.</param>
public sealed record ColumnFit(int ColumnDefId, string TableCode, MethodologyVersionInfo Methodology, string OutputCode, bool WithTemplate)
{
    /// <summary>The result is in a unit of another dimension than the column.</summary>
    public bool IsOfOtherUnit { get; init; }

    /// <summary>Unit of the column; <c>null</c> - it has none.</summary>
    public int? ColumnUnitId { get; init; }
}

/// <summary>The decision about one column.</summary>
/// <param name="Column">Column.</param>
/// <param name="Fits">Results that belong to it.</param>
/// <param name="Reason">Why it stays empty; <c>null</c> - it is connected to its only result.</param>
public sealed record ColumnConnection(UnconnectedColumn Column, IReadOnlyList<ColumnFit> Fits, UnconnectedReason? Reason);

/// <summary>The decisions about all result columns of a version that nothing fills.</summary>
/// <param name="TemplateVersionId">Template version.</param>
/// <param name="Columns">Decisions in the order of the sheets, tables and columns.</param>
/// <param name="Versions">Published and withdrawn versions of the methodologies.</param>
public sealed record TemplateConnectionPlan(
    int TemplateVersionId, IReadOnlyList<ColumnConnection> Columns, IReadOnlyList<MethodologyVersionInfo> Versions)
{
    /// <summary>How many columns a line names; it has their full number too, and the page says how many more there are.</summary>
    public const int MaxNames = 5;

    /// <summary>Nothing to connect.</summary>
    public static TemplateConnectionPlan Empty { get; } = new(0, [], []);

    /// <summary>Columns to connect.</summary>
    public IReadOnlyList<ColumnConnection> Connected { get; } = [.. Columns.Where(c => c.Reason is null)];

    /// <summary>The answer in names, for the dialog.</summary>
    /// <param name="mixedUnits">Formulas of the version that combine different units.</param>
    public TemplateConnectionsDto ToDto(IReadOnlyList<MixedUnitsDto> mixedUnits)
    {
        var left = Columns.Where(c => c.Reason is not null).ToList();
        return new TemplateConnectionsDto(
            Connected.Count,
            left.Count,
            [
                .. Connected
                    .GroupBy(c => (c.Column.TableDefId, c.Fits[0].Methodology.MethodologyId))
                    .Select(g => new ConnectedColumnsDto(
                        g.First().Column.SheetNameL10n, g.First().Column.TableNameL10n, g.First().Fits[0].Methodology.NameL10n, g.Count())),
            ],
            [
                .. left
                    .GroupBy(c => (c.Reason, c.Column.TableDefId, Methodologies: string.Join(',', Methodologies(c).Select(m => m.MethodologyId))))
                    .Select(g => new LeftColumnsDto(
                        g.Key.Reason!.Value, g.First().Column.SheetNameL10n, g.First().Column.TableNameL10n,
                        [.. g.Take(MaxNames).Select(c => c.Column.ColumnNameL10n)], g.Count(),
                        [.. Methodologies(g.First()).Select(m => m.NameL10n)])),
            ],
            mixedUnits);
    }

    /// <summary>What was connected, for the journal of publications; <c>null</c> - nothing.</summary>
    /// <remarks>⛔ <c>tableDefIds</c> is read when a project opens again: its months are older than the connection of these tables.</remarks>
    public string? ToJournal()
        => Connected.Count == 0
            ? null
            : JsonSerializer.Serialize(new
            {
                connectedColumns = Connected.Count,
                tableDefIds = Connected.Select(c => c.Column.TableDefId).Distinct().Order(),
                connected = Connected
                    .GroupBy(c => (c.Column.TableCode, c.Fits[0].Methodology.Code, c.Fits[0].OutputCode))
                    .Select(g => new { table = g.Key.TableCode, methodology = g.Key.Code, output = g.Key.OutputCode, columns = g.Count() }),
            });

    private static List<MethodologyVersionInfo> Methodologies(ColumnConnection column)
        => [.. column.Fits.Select(f => f.Methodology).DistinctBy(m => m.MethodologyId).OrderBy(m => m.MethodologyId)];
}
