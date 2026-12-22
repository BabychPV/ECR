// src/Ecr.Application/Documents/PatchCellsHandler.SeenValue.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// A cell kept in another month's row: the version the user holds is of the row of the month he opened, so it says nothing
/// about this cell. What protects it is the value he saw (<see cref="PatchCell.Expected"/>).
/// </summary>
public sealed partial class PatchCellsHandler
{
    /// <summary>
    /// Refuses the save when a cell of another month no longer holds what the user saw; returns the values found, for the
    /// store to check once more under the lock of the row.
    /// </summary>
    /// <remarks>
    /// Two steps on purpose: here the value on screen is compared with the stored one by the column type, there the stored
    /// one with itself, exactly. Whatever is saved between the two is caught by the second.
    /// <para>
    /// Not a conflict: the value has changed and come back; the cell already holds what is being saved (nothing is lost, and
    /// a repeated request whose answer never arrived succeeds); the stored value was computed by the system and the user
    /// puts a manual one instead.
    /// </para>
    /// </remarks>
    private async Task<Dictionary<CellAddress, CellValueData?>> EnsureOwnersHoldSeenValuesAsync(
        RequestContext context,
        List<CellRecord> upserts,
        List<CellAddress> deletes,
        Dictionary<long, string> rowKeyById,
        Dictionary<CellAddress, CellValueData> stored,
        CancellationToken ct)
    {
        var culture = NumberCulture.ForLanguage(currentUser.Language);
        var cells = CellsByAddress(context);
        var created = context.Creations.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);

        var expected = new Dictionary<CellAddress, CellValueData?>();
        var stale = new Dictionary<CellAddress, CellValueData?>();
        var unseen = 0;

        foreach (var (address, value) in upserts.Select(u => (u.Address, Value: (CellValueData?)u.Value))
                     .Concat(deletes.Select(d => (d, Value: (CellValueData?)null)))
                     .Where(c => c.Item1.PeriodKey != context.PeriodKey))
        {
            var now = stored.GetValueOrDefault(address);
            expected[address] = now;
            if (SeenCellValue.Same(value, now))
            {
                continue;
            }

            var rowKey = rowKeyById[address.TableRowId];
            var column = context.Snapshot.ColumnsById[address.ColumnDefId];
            var seen = cells.GetValueOrDefault((rowKey, column.Code))?.Expected;
            if (seen is null && !created.Contains(rowKey))
            {
                unseen++;
            }
            else if (now is not { IsCalculated: true } && !SeenCellValue.Matches(seen?.Value, now, column, culture))
            {
                // A row the user is only now creating showed him nothing: a value under its key is somebody else's.
                stale[address] = now;
            }
        }

        if (unseen > 0)
        {
            throw UnseenValueRefusal(unseen);
        }

        return stale.Count == 0
            ? expected
            : throw await SeenValueConflictAsync(context, rowKeyById, stale, ct).ConfigureAwait(false);
    }

    /// <summary>The save does not say what its cells held: a page left open through the update, or a client that never says.</summary>
    private static ConcurrencyConflictException UnseenValueRefusal(int count)
        => new(
            ErrorCodes.CellConflict,
            $"Cells of another month without the value the user saw: {count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CELL-0409.reloadPage",
                ["count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>The ordinary cell conflict: both values, who changed it and when.</summary>
    /// <param name="context">Request context.</param>
    /// <param name="rowKeyById">Row keys by the ids of the rows the cells are kept in.</param>
    /// <param name="stale">Cells at the addresses they are kept at, with the value they hold now.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<ConcurrencyConflictException> SeenValueConflictAsync(
        RequestContext context,
        Dictionary<long, string> rowKeyById,
        IReadOnlyDictionary<CellAddress, CellValueData?> stale,
        CancellationToken ct)
    {
        var cells = CellsByAddress(context);
        var shown = stale.Keys.OrderBy(a => a.TableRowId).ThenBy(a => a.ColumnDefId).Take(MaxConflictDetails).ToList();
        var scope = await access.ReadScopeAsync(context.Profile, context.Instance.DocumentId, ct).ConfigureAwait(false);
        var readable = shown.Where(a => scope.InPeriod(a.PeriodKey).CanReadColumn(a.ColumnDefId)).ToHashSet();
        var changes = readable.Count == 0
            ? new Dictionary<(long, int), LastCellChange>()
            : await auditReader
                .ReadLastChangesAsync(
                    context.Instance.DocumentId,
                    [.. readable.Select(a => (a.TableRowId, a.ColumnDefId))],
                    clock.UtcNow.AddMonths(-ConflictAuditWindowMonths),
                    ct)
                .ConfigureAwait(false);

        var rows = stale.Keys.Select(a => rowKeyById[a.TableRowId]).Distinct(StringComparer.Ordinal).Count();

        return new ConcurrencyConflictException(
            ErrorCodes.CellConflict,
            $"Cells changed since the user saw them: {stale.Count}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CELL-0409.batchStale",
                ["rowCount"] = rows.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["conflicts"] = shown.Select(address =>
                {
                    var rowKey = rowKeyById[address.TableRowId];
                    var code = context.Snapshot.ColumnsById[address.ColumnDefId].Code;
                    var last = changes.GetValueOrDefault((address.TableRowId, address.ColumnDefId));

                    return new CellConflictDto(
                        rowKey,
                        code,
                        cells.GetValueOrDefault((rowKey, code))?.Value,
                        readable.Contains(address) && stale[address] is { } now ? Scalar(now) : null,
                        last is null ? null : CellChangeOrigins.IsHuman(last.Origin) ? last.ChangedByDisplayName : SystemUser,
                        last?.Origin,
                        last?.ChangedAt,

                        // Of the opened month, as in the request: with it "Keep mine" passes the row check.
                        context.Versions.GetValueOrDefault(rowKey) ?? string.Empty);
                }).ToList(),
                [MoreConflictsDetail] = (stale.Count - shown.Count).ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    private static Dictionary<(string RowKey, string ColumnCode), PatchCell> CellsByAddress(RequestContext context)
        => context.Updates.Concat(context.Creations)
            .SelectMany(row => (row.Cells ?? []).Select(cell => (row.RowKey, Cell: cell)))
            .ToDictionary(c => (c.RowKey, c.Cell.ColumnCode), c => c.Cell);

    /// <summary>Where the cells of another month among the given ones are kept: address in the opened month → owner's address.</summary>
    private async Task<Dictionary<(long TableRowId, int ColumnDefId), CellAddress>> OwnersOfAsync(
        RequestContext context, IReadOnlyList<StaleCell> cells, CancellationToken ct)
    {
        var rowIds = cells.Where(c => c.TableRowId is not null).Select(c => c.TableRowId!.Value).Distinct().ToList();
        var plan = await PlanOwnerBaselineAsync(
                [(
                    context,
                    new CellChangeLists([], [], rowIds, context.RowIds.ToDictionary(p => p.Value, p => p.Key), []),
                    [.. cells.Where(c => c.ColumnDefId is not null).Select(c => c.ColumnDefId!.Value).Distinct()])],
                ct)
            .ConfigureAwait(false);

        return plan is null
            ? []
            : plan.OwnerToLogical.ToDictionary(p => (p.Value.TableRowId, p.Value.ColumnDefId), p => p.Key);
    }

    /// <summary>Cells the store found changed under the lock; <c>null</c> - the conflict is of another kind.</summary>
    private static IReadOnlyDictionary<CellAddress, CellValueData?>? StaleCells(ConcurrencyConflictException ex)
        => ex.Details?.GetValueOrDefault(CellChangeSet.StaleCellsDetail) as IReadOnlyDictionary<CellAddress, CellValueData?>;
}
