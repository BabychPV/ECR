using Ecr.Application.Ports;

namespace Ecr.Adapters.Excel;

/// <summary>
/// A table with an active "rows from permit" binding (Permits, PM-10) does not accept values of the mapped columns from an Excel workbook
/// (row key, limit, reference columns).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ The values of mapped columns are written by the machine. Limit and reference columns are already closed by the access decision ("read-only"),
/// but the key column is not required to be, and the workbook would overwrite the permit row key. The protection requirement must
/// not depend on how the column is configured.
/// </para>
/// <para>
/// The workbook does not create new rows even without a permit (the import rejects them with <c>ECR-ROW-0404</c>), so the guard does not touch them.
/// The rejection uses the existing reason key <c>deny.ColumnReadOnly</c>: there are no new catalog keys. The remaining columns of existing rows
/// (facts) are imported as usual.
/// </para>
/// </remarks>
public static class PermitBoundImportGuard
{
    /// <summary>Rejection reason code - the same as in access decisions.</summary>
    public const string ReasonCode = "ECR-ACCS-0403";

    /// <summary>Removes values of mapped columns from the diff changes; they become rejections.</summary>
    /// <param name="diff">Table diff.</param>
    /// <param name="lockedColumnCodes">Codes of mapped columns (all roles).</param>
    /// <returns>Diff without the forbidden changes.</returns>
    public static TableDiff Apply(TableDiff diff, IReadOnlySet<string> lockedColumnCodes)
    {
        ArgumentNullException.ThrowIfNull(diff);
        ArgumentNullException.ThrowIfNull(lockedColumnCodes);

        var rejected = new List<ImportRejection>(diff.Rejected);

        var kept = new List<ImportChange>(diff.Changes.Count);
        foreach (var change in diff.Changes)
        {
            if (!lockedColumnCodes.Contains(change.ColumnCode))
            {
                kept.Add(change);
                continue;
            }

            rejected.Add(new ImportRejection(
                change.RowKey,
                change.ColumnCode,
                ReasonCode,
                "Колонку заповнює дозвіл: значення з книги не приймається.",
                change.TableCode,
                change.TableNameL10n,
                MessageKey: "deny.ColumnReadOnly"));
        }

        var overwritable = diff.Overwritable?.Where(c => !lockedColumnCodes.Contains(c.ColumnCode)).ToList();

        return diff with { Changes = kept, Rejected = rejected, Overwritable = overwritable };
    }
}
