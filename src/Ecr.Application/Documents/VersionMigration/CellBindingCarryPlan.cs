// src/Ecr.Application/Documents/VersionMigration/CellBindingCarryPlan.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>A binding that goes to the cell its column has become.</summary>
/// <param name="Source">The cell on the source version.</param>
/// <param name="TargetColumnDefId">The column on the target version.</param>
public sealed record CarriedPiCell(PiCell Source, int TargetColumnDefId);

/// <summary>A cell, or all cells of a column that is gone, that no longer gets its PI source.</summary>
/// <param name="Kind">Why (<see cref="CellBindingCarryPlan"/>).</param>
/// <param name="Path"><c>SHEET.TABLE.COLUMN</c>, with the row for a single cell.</param>
/// <param name="Address">The source; several ones of a column in a row.</param>
/// <param name="Cells">How many cells.</param>
/// <param name="Field">What is different in the new version.</param>
/// <param name="OldValue">What it was.</param>
/// <param name="NewValue">What it becomes.</param>
/// <param name="NewAddress">The source the cell has on the new version instead.</param>
public sealed record LostPiCell(
    string Kind, string Path, string Address, int Cells, string? Field = null, string? OldValue = null, string? NewValue = null, string? NewAddress = null);

/// <summary>
/// F342: which PI bindings of cells a move takes along. A binding belongs to one version of the template, and the copy of a version takes only those under
/// the same code; that one column has become another is known only from the move.
/// </summary>
/// <param name="Carry">These go along.</param>
/// <param name="Lost">These do not, and the person is told before the confirmation.</param>
public sealed record CellBindingCarryPlan(IReadOnlyList<CarriedPiCell> Carry, IReadOnlyList<LostPiCell> Lost)
{
    /// <summary>The column is not in the new version: one item for all its cells.</summary>
    public const string RemovedKind = "PiSourceRemoved";

    /// <summary>Something else fills the cell on the new version.</summary>
    public const string TakenKind = "PiSourceTaken";

    /// <summary>The unit, the type, the month or the row is another one, or the binding was removed on the new version.</summary>
    public const string DiffersKind = "PiSourceNotFitting";

    /// <summary>Other projects use the new version already: a new binding would fill their cells too.</summary>
    public const string OthersKind = "PiSourceSharedVersion";

    /// <summary>How many addresses of a removed column are named.</summary>
    public const int MaxAddresses = 3;

    /// <summary>Nothing is bound.</summary>
    public static CellBindingCarryPlan None { get; } = new([], []);

    /// <summary>Decides for every bound cell of the source version. ⛔ Nothing is left out without a word.</summary>
    /// <param name="from">Source version.</param>
    /// <param name="to">Target version.</param>
    /// <param name="plan">The columns, as the move takes them.</param>
    /// <param name="cells">Bindings of both versions (<see cref="ICellBindingCarryStore.ListAsync"/>).</param>
    /// <param name="others">Another project has documents on the target version.</param>
    public static CellBindingCarryPlan Of(
        TemplateVersionSnapshot from, TemplateVersionSnapshot to, VersionMigrationPlan plan, IReadOnlyList<PiCell> cells, bool others)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(cells);
        var before = ColumnsOf(from);
        var after = ColumnsOf(to);
        var columns = plan.Columns.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);
        var there = cells.Where(c => c.VersionId == to.TemplateVersionId).ToLookup(c => (c.ColumnDefId, c.RowKey.ToUpperInvariant()));
        var carry = new List<CarriedPiCell>();
        var lost = new List<LostPiCell>();
        var removed = new List<(string Path, string Address)>();
        foreach (var cell in cells.Where(c => c.VersionId == from.TemplateVersionId && c.IsActive))
        {
            // A column deleted on the source version already shows nothing.
            if (!before.TryGetValue(cell.ColumnDefId, out var old))
            {
                continue;
            }

            if (!columns.TryGetValue(cell.ColumnDefId, out var id) || !after.TryGetValue(id, out var now))
            {
                removed.Add((old.Path, cell.Address));
                continue;
            }

            var path = $"{old.Path} [{cell.RowKey}]";
            var known = there[(id, cell.RowKey.ToUpperInvariant())].ToList();
            if (known.Find(k => k.IsActive) is { } taken)
            {
                if (taken.FieldMapId != cell.FieldMapId)
                {
                    lost.Add(new LostPiCell(TakenKind, path, cell.Address, 1, NewAddress: taken.Address));
                }
            }
            else if (known.Count > 0)
            {
                lost.Add(new LostPiCell(DiffersKind, path, cell.Address, 1));
            }
            else if (Difference(cell, path, old, now) is { } different)
            {
                lost.Add(different);
            }
            else if (others)
            {
                lost.Add(new LostPiCell(OthersKind, path, cell.Address, 1));
            }
            else
            {
                carry.Add(new CarriedPiCell(cell, id));
            }
        }

        lost.InsertRange(0, removed.GroupBy(r => r.Path, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var addresses = g.Select(r => r.Address).Distinct(StringComparer.Ordinal).ToList();
            return new LostPiCell(
                RemovedKind, g.Key, string.Join(", ", addresses.Take(MaxAddresses)) + (addresses.Count > MaxAddresses ? ", …" : string.Empty), g.Count());
        }));
        return new CellBindingCarryPlan(carry, lost);

        LostPiCell? Difference(PiCell cell, string path, Place old, Place now)
        {
            if (now.Column.DataType is not (CellDataType.Decimal or CellDataType.Int) || now.Column.DataType != old.Column.DataType)
            {
                return new LostPiCell(
                    DiffersKind, path, cell.Address, 1, nameof(ColumnDef.DataType), old.Column.DataType.ToString(), now.Column.DataType.ToString());
            }

            if (!to.RowsByKey.TryGetValue((now.Table.Id, cell.RowKey), out var row) || row.IsDeleted
                || now.Column.IsMonthColumn != old.Column.IsMonthColumn || now.Column.MonthNumber != old.Column.MonthNumber
                || now.Table.LayoutKind != old.Table.LayoutKind)
            {
                return new LostPiCell(DiffersKind, path, cell.Address, 1);
            }

            var oldUnit = old.Column.UnitId ?? from.RowsByKey.GetValueOrDefault((old.Table.Id, cell.RowKey))?.UnitId;
            var newUnit = now.Column.UnitId ?? row.UnitId;
            return oldUnit == newUnit
                ? null
                : new LostPiCell(DiffersKind, path, cell.Address, 1, nameof(ColumnDef.UnitId), Text(oldUnit), Text(newUnit));
        }

        static string? Text(int? id) => id?.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The same without the cells that a formula, a mapping or a time window fills on the new version.</summary>
    /// <param name="filled">Column and row.</param>
    /// <param name="from">Source version.</param>
    public CellBindingCarryPlan Without(IReadOnlySet<(int ColumnDefId, string RowKey)> filled, TemplateVersionSnapshot from)
    {
        ArgumentNullException.ThrowIfNull(filled);
        ArgumentNullException.ThrowIfNull(from);
        if (filled.Count == 0)
        {
            return this;
        }

        var paths = ColumnsOf(from);
        return new CellBindingCarryPlan(
            [.. Carry.Where(c => !IsFilled(c))],
            [.. Lost, .. Carry.Where(IsFilled).Select(c => new LostPiCell(TakenKind, $"{paths[c.Source.ColumnDefId].Path} [{c.Source.RowKey}]", c.Source.Address, 1))]);

        bool IsFilled(CarriedPiCell cell) => filled.Contains((cell.TargetColumnDefId, cell.Source.RowKey));
    }

    /// <summary>What the report shows. The address of a source is for those who may see the sources.</summary>
    /// <param name="withAddresses">The reader may.</param>
    public IReadOnlyList<VersionMigrationItem> Items(bool withAddresses)
        => ItemsOf(Lost, withAddresses);

    /// <summary>The same for some of them.</summary>
    /// <param name="lost">Cells.</param>
    /// <param name="withAddresses">The reader may see the sources.</param>
    public static IReadOnlyList<VersionMigrationItem> ItemsOf(IEnumerable<LostPiCell> lost, bool withAddresses)
    {
        ArgumentNullException.ThrowIfNull(lost);
        return
        [
            .. lost.Select(l => new VersionMigrationItem(
                withAddresses ? $"{l.Path} ← {l.Address}{(l.NewAddress is null ? string.Empty : $" → {l.NewAddress}")}" : l.Path,
                l.Kind, ChangeClass.Presentation, l.Cells, l.Field, l.OldValue, l.NewValue)),
        ];
    }

    private sealed record Place(string Path, TableDef Table, ColumnDef Column);

    private static Dictionary<int, Place> ColumnsOf(TemplateVersionSnapshot version)
        => version.Sheets.Where(s => !s.IsDeleted)
            .SelectMany(s => s.Tables.Where(t => !t.IsDeleted)
                .SelectMany(t => t.Columns.Where(c => !c.IsDeleted).Select(c => new Place($"{s.Code}.{t.Code}.{c.Code}", t, c))))
            .DistinctBy(p => p.Column.Id).ToDictionary(p => p.Column.Id);
}
