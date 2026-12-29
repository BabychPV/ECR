// src/Ecr.Application/Documents/StepTableReads.cs
using System.Text.Json;
using Ecr.Application.Audit;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>What a step of a calculation read from another table, one entry per read (never one per row).</summary>
/// <param name="Table">Name of the table, or of all the read went over; <c>null</c> - the document has it no more.</param>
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
        IReadOnlyList<long> Tables, IReadOnlyList<string> Columns, int Rows, string? Row, string? Value, string? Unit, int Times);

    /// <summary>What a step recorded beyond its plain inputs.</summary>
    /// <param name="TellsMore">There is such a part at all.</param>
    /// <param name="Reads">Reads of other tables.</param>
    /// <param name="LeftOut">The record left some of them out.</param>
    /// <param name="Depends">Tables and columns the step rests on; <c>null</c> - not all of it is recorded.</param>
    internal sealed record RecordedStep(
        bool TellsMore, IReadOnlyList<Recorded> Reads, bool LeftOut, IReadOnlyList<(long Table, IReadOnlyList<string> Columns)>? Depends)
    {
        public static readonly RecordedStep Plain = new(false, [], false, null);
    }

    /// <summary>What the step recorded beyond its plain inputs.</summary>
    /// <param name="step">Recorded step.</param>
    public static RecordedStep Of(CalculationStepRecord step)
    {
        // Most steps have no such part: they are not parsed twice.
        if (step.TraceJson is not { } json || !json.Contains("\"depends\":", StringComparison.Ordinal))
        {
            return RecordedStep.Plain;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("depends", out var depends))
            {
                return RecordedStep.Plain;
            }

            return new RecordedStep(
                TellsMore: true,
                root.TryGetProperty("reads", out var list) ? [.. list.EnumerateArray().Select(Read)] : [],
                root.TryGetProperty("readsLeftOut", out var more) && more.ValueKind == JsonValueKind.True,
                depends.ValueKind == JsonValueKind.Array
                    ? [.. depends.EnumerateArray().Select(d => (d.GetProperty("table").GetInt64(), Codes(d.GetProperty("columns"))))]
                    : null);
        }
        catch (JsonException)
        {
            return RecordedStep.Plain;
        }
    }

    /// <summary>The registries a step rests on.</summary>
    /// <param name="Recorded">The step says something of them; otherwise it was recorded before.</param>
    /// <param name="Codes">Their codes; <c>null</c> - not all of them are known.</param>
    internal sealed record RecordedRegistries(bool Recorded, IReadOnlyList<string>? Codes)
    {
        public static readonly RecordedRegistries Unknown = new(false, null);
    }

    /// <summary>The registries the step recorded.</summary>
    /// <param name="step">Recorded step.</param>
    public static RecordedRegistries RegistriesOf(CalculationStepRecord step)
    {
        if (step.TraceJson is not { } json || !json.Contains("\"registries\":", StringComparison.Ordinal))
        {
            return RecordedRegistries.Unknown;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("registries", out var registries)
                ? new RecordedRegistries(true, registries.ValueKind == JsonValueKind.Array ? Codes(registries) : null)
                : RecordedRegistries.Unknown;
        }
        catch (JsonException)
        {
            return RecordedRegistries.Unknown;
        }
    }

    private static Recorded Read(JsonElement read)
        => new(
            [.. read.GetProperty("tables").EnumerateArray().Select(t => t.GetInt64())],
            Codes(read.GetProperty("columns")),
            read.GetProperty("rows").GetInt32(),
            read.GetProperty("row").GetString(),
            read.GetProperty("value").GetString(),
            read.GetProperty("unit").GetString(),
            read.GetProperty("times").GetInt32());

    private static List<string> Codes(JsonElement codes) => [.. codes.EnumerateArray().Select(c => c.GetString() ?? string.Empty)];

    /// <summary>Asks for the tables of the steps.</summary>
    /// <param name="steps">Shown steps.</param>
    /// <param name="byRights">The reader has limits: what the steps rest on is asked too.</param>
    /// <param name="rows">Rows.</param>
    /// <param name="metadata">Template versions; <c>null</c> - only tests that build a handler by hand.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task LoadAsync(
        List<RecordedStep> steps, bool byRights, IRowStore rows, IMetadataCache? metadata, long documentId, PeriodKey period,
        string language, CancellationToken ct)
    {
        var reads = steps.SelectMany(s => s.Reads).ToList();
        var asked = reads.SelectMany(r => r.Tables).ToHashSet();
        if (byRights)
        {
            asked.UnionWith(steps.SelectMany(s => s.Depends ?? []).Select(d => d.Table));
        }

        if (asked.Count == 0 || metadata is null)
        {
            return;
        }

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
            .Where(r => r is { Row: not null, Tables.Count: 1 } && _tables.TryGetValue(r.Tables[0], out var known)
                        && NameOf(known.Table, r.Row, language) is null)
            .Select(r => r.Tables[0])
            .Distinct()
            .ToList();
        if (unnamed.Count > 0)
        {
            _rows = await rows.GetRowIdsBatchAsync(unnamed, period, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the reader may read all the step rests on. What the record does not prove is not shown.</summary>
    /// <param name="step">Recorded step.</param>
    /// <param name="scope">What the reader may read; <c>null</c> - everything.</param>
    public bool MayRead(RecordedStep step, DocumentReadScope? scope)
        => scope is null
           || (step.Depends is { } depends
               && depends.All(d => _tables.TryGetValue(d.Table, out var known)
                                   && scope.CanReadTable(known.Table.Id)
                                   && d.Columns.All(c => known.Columns.TryGetValue(c, out var column) && scope.CanReadColumn(column.Id))));

    /// <summary>The reads of a step with the names of the template.</summary>
    /// <param name="step">Recorded step.</param>
    /// <param name="language">Language of the reader.</param>
    /// <returns>The reads; <c>null</c> - none.</returns>
    public IReadOnlyList<CalculationStepReadDto>? Named(RecordedStep step, string language)
        => step.Reads.Count == 0 ? null : [.. step.Reads.Select(r => Named(r, language))];

    private CalculationStepReadDto Named(Recorded read, string language)
    {
        var known = read.Tables.Where(_tables.ContainsKey).Select(t => _tables[t]).ToList();
        var single = read is { Row: not null, Tables.Count: 1 } && known.Count == 1 ? known[0].Table : null;
        var row = single is null ? null : NameOf(single, read.Row!, language);
        return new CalculationStepReadDto(
            known.Count == 0 ? null : string.Join(", ", known.Select(t => t.Table.NameL10n.Get(language) ?? t.Table.Code).Distinct()),
            [.. read.Columns.Select(c => Named(c, known, language))],
            read.Rows,
            row,
            single is null || row is not null ? null : NumberOf(read.Tables[0], single, read.Row!),
            read.Value,
            read.Unit,
            read.Times);
    }

    private static CalculationStepReadColumnDto Named(
        string code, List<(TableDef Table, Dictionary<string, ColumnDef> Columns)> tables, string language)
        => tables.Select(t => t.Columns.GetValueOrDefault(code)).FirstOrDefault(c => c is not null) is { } column
            ? new CalculationStepReadColumnDto(column.HeaderL10n.Get(language) ?? column.Code, column.IsMonthColumn ? column.MonthNumber : null)
            : new CalculationStepReadColumnDto(code, null);

    private static string? NameOf(TableDef table, string rowKey, string language)
        => table.Rows.FirstOrDefault(r => !r.IsDeleted && r.RowKeyValue == rowKey)?.LabelL10n.Get(language) is { Length: > 0 } name ? name : null;

    private int? NumberOf(long tableInstanceId, TableDef table, string rowKey)
        => _rows.TryGetValue(tableInstanceId, out var live)
           && CellChangeRowPositions.Of(live, table.Rows).TryGetValue(rowKey, out var position)
            ? position
            : null;
}
