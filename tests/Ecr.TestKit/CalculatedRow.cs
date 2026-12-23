// tests/Ecr.TestKit/CalculatedRow.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.TestKit;

/// <summary>
/// A template row whose numbers are calculation results. The source reader and the source state know such a row by
/// <c>RowDef.CalculationRole</c>, so a test that writes a result for it needs the row in the template.
/// </summary>
public static class CalculatedRow
{
    /// <summary>Adds the row to the table definition, unless it is there.</summary>
    /// <param name="db">Context.</param>
    /// <param name="tableDefId">Table definition.</param>
    /// <param name="rowKey">Row key.</param>
    public static async Task EnsureAsync(EcrDbContext db, int tableDefId, string rowKey)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (await db.RowDefs.AnyAsync(r => r.TableDefId == tableDefId && r.RowKeyValue == rowKey))
        {
            return;
        }

        var ordinal = await db.RowDefs.Where(r => r.TableDefId == tableDefId).Select(r => (int?)r.Ordinal).MaxAsync() ?? 0;
        var row = new RowDef(
            tableDefId, RowKey.Create(rowKey), ordinal + 1,
            new LocalizedText(new Dictionary<string, string> { ["en"] = rowKey }), RowKind.Item);
        row.SetCalculationRole(RowCalculationRole.Calculated);
        db.RowDefs.Add(row);
        await db.SaveChangesAsync();
    }
}
