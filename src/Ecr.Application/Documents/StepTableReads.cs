// src/Ecr.Application/Documents/StepTableReads.cs
using System.Text.Json;
using Ecr.Application.Audit;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>What a step of a calculation read from another table, one entry per read (never one per row).</summary>
/// <param name="Table">Name of the table; <c>null</c> - the document has it no more.</param>
/// <param name="Columns">Columns the value is made of; empty - rows were counted.</param>
/// <param name="Rows">Rows that counted, also those with an empty cell.</param>
/// <param name="Row">Name of the row, when there was one and it has a name.</param>
/// <param name="RowNumber">Its number on the sheet, when it has no name; <c>null</c> - several rows, or the row is gone.</param>
/// <param name="Value">What the formula got; <c>null</c> - nothing, or different values each time.</param>
/// <param name="Unit">Unit of a single cell.</param>
/// <param name="Times">More than one - the read was repeated with different results.</param>
public sealed record CalculationStepReadDto(
    string? Table,
    IReadOnlyList<CalculationStepReadColumnDto> Columns,
    int Rows,
    string? Row,
    int? RowNumber,
    string? Value,
    string? Unit,
    int Times);

/// <summary>A column a step read.</summary>
/// <param name="Name">Its name in the template.</param>
/// <param name="Month">The month it holds; <c>null</c> - it is not a column of a month.</param>
public sealed record CalculationStepReadColumnDto(string Name, int? Month);

/// <summary>
/// The reads of other tables in the recorded steps. The record is one for all readers and holds ids and codes; the names and the rights are
/// asked here, when a person reads it.
/// </summary>
/// <remarks>Price: nothing without such reads; else one command for the tables, and one for the numbers of the rows without a name.</remarks>
internal sealed class StepTableReads
{
    private readonly Dictionary<long, (TableDef Table, Dictionary<string, ColumnDef> Columns)> _tables = [];
    private IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> _rows = new Dictionary<long, IReadOnlyDictionary<string, long>>();

    /// <summary>A read as it is recorded.</summary>
    internal sealed record Recorded(
        long Table, IReadOnlyList<string> Columns, IReadOnlyList<string> Conditions, int Rows, string? Row, string? Value, string? Unit, int Times);

    /// <summary>What the step recorded of its reads.</summary>
    /// <param name="step">Recorded step.</param>
    /// <returns>The reads, and whether the record left some out.</returns>
    public static (IReadOnlyList<Recorded> Reads, bool LeftOut) Of(CalculationStepRecord step)
    {
        // Most steps read no other table: they are not parsed twice.
        if (step.TraceJson is not { } json || !json.Contains("\"reads", StringComparison.Ordinal))
        {
            return ([], false);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ([], false);
            }

            var reads = root.TryGetProperty("reads", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(Read).ToList()
                : [];
            return (reads, root.TryGetProperty("readsLeftOut", out var more) && more.ValueKind == JsonValueKind.True);
        }
        catch (JsonException)
        {
            return ([], false);
        }
    }

    private static Recorded Read(JsonElement read)
        => new(
            read.GetProperty("table").GetInt64(),
            Codes(read.GetProperty("columns")),
            Codes(read.GetProperty("conditions")),
            read.GetProperty("rows").GetInt32(),
            read.GetProperty("row").GetString(),
            read.GetProperty("value").GetString(),
            read.GetProperty("unit").GetString(),
            read.GetProperty("times").GetInt32());

    private static List<string> Codes(JsonElement codes) => [.. codes.EnumerateArray().Select(c => c.GetString() ?? string.Empty)];

    /// <summary>Asks for the names of what was read.</summary>
    /// <param name="reads">Reads of all shown steps.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="metadata">Template versions; <c>null</c> - only tests that build a handler by hand.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task LoadAsync(
        List<Recorded> reads, IRowStore rows, IMetadataCache? metadata, long documentId, PeriodKey period, string language,
        CancellationToken ct)
    {
        if (reads.Count == 0 || metadata is null)
        {
            return;
        }

        var asked = reads.Select(r => r.Table).ToHashSet();
        foreach (var instance in (await rows.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false))
                     .Where(i => asked.Contains(i.TableInstanceId)))
        {
            var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
            if (snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId) is { } table)
            {
                var columns = new Dictionary<string, ColumnDef>(StringComparer.OrdinalIgnoreCase);
                foreach (var column in snapshot.ColumnsById.Values.Where(c => c.TableDefId == table.Id && !c.IsDeleted))
                {
                    columns.TryAdd(column.Code, column);
                }

                _tables[instance.TableInstanceId] = (table, columns);
            }
        }

        var unnamed = reads
            .Where(r => r.Row is { } row && _tables.TryGetValue(r.Table, out var known) && NameOf(known.Table, row, language) is null)
            .Select(r => r.Table)
            .Distinct()
            .ToList();
        if (unnamed.Count > 0)
        {
            _rows = await rows.GetRowIdsBatchAsync(unnamed, period, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The reads of a step for a reader.</summary>
    /// <param name="reads">Recorded reads.</param>
    /// <param name="scope">What the reader may see; <c>null</c> - everything.</param>
    /// <param name="language">Language of the reader.</param>
    /// <returns>
    /// The reads the reader may see; <c>null</c> - none. <c>Hidden</c>: there are others. Every column has a say, also one of a condition: how many
    /// rows matched it tells what is in it.
    /// </returns>
    public (IReadOnlyList<CalculationStepReadDto>? Reads, bool Hidden) Show(
        IReadOnlyList<Recorded> reads, DocumentReadScope? scope, string language)
    {
        var shown = new List<CalculationStepReadDto>();
        foreach (var read in reads)
        {
            if (!_tables.TryGetValue(read.Table, out var found))
            {
                if (scope is null)
                {
                    shown.Add(new CalculationStepReadDto(
                        null, [.. read.Columns.Select(c => new CalculationStepReadColumnDto(c, null))], read.Rows, null, null, read.Value,
                        read.Unit, read.Times));
                }

                continue;
            }

            var (table, columns) = found;
            if (scope is not null
                && (!scope.CanReadTable(table.Id)
                    || read.Columns.Concat(read.Conditions)
                        .Any(c => !columns.TryGetValue(c, out var column) || !scope.CanReadColumn(column.Id))))
            {
                continue;
            }

            var name = read.Row is { } key ? NameOf(table, key, language) : null;
            shown.Add(new CalculationStepReadDto(
                table.NameL10n.Get(language) ?? table.Code,
                [.. read.Columns.Select(c => columns.TryGetValue(c, out var column)
                    ? new CalculationStepReadColumnDto(column.HeaderL10n.Get(language) ?? column.Code, column.IsMonthColumn ? column.MonthNumber : null)
                    : new CalculationStepReadColumnDto(c, null))],
                read.Rows,
                name,
                name is null && read.Row is { } unnamed ? NumberOf(read.Table, table, unnamed) : null,
                read.Value,
                read.Unit,
                read.Times));
        }

        return (shown.Count == 0 ? null : shown, shown.Count < reads.Count);
    }

    private static string? NameOf(TableDef table, string rowKey, string language)
        => table.Rows.FirstOrDefault(r => !r.IsDeleted && r.RowKeyValue == rowKey)?.LabelL10n.Get(language) is { Length: > 0 } name ? name : null;

    private int? NumberOf(long tableInstanceId, TableDef table, string rowKey)
        => _rows.TryGetValue(tableInstanceId, out var live)
           && CellChangeRowPositions.Of(live, table.Rows).TryGetValue(rowKey, out var position)
            ? position
            : null;
}
