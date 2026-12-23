// src/Ecr.Application/Permits/History/CellPartsSeen.cs
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Permits.History;

/// <summary>The parts a person saw against the stored ones: one rule for saving parts and for clearing the cell they divide.</summary>
internal static class CellPartsSeen
{
    /// <summary>Whether the values are the stored ones; a part that is not entered and a part that is not stored are the same.</summary>
    /// <param name="seen">Values A, B, …; <c>null</c> - not entered.</param>
    /// <param name="stored">Stored parts of the cell.</param>
    public static bool Same(IReadOnlyList<decimal?> seen, IReadOnlyList<CellPermitPart> stored)
    {
        var values = Values(stored);
        return Enumerable.Range(0, Math.Max(seen.Count, values.Count))
            .All(i => (i < seen.Count ? seen[i] : null) == (i < values.Count ? values[i] : null));
    }

    /// <summary>The stored values A, B, … in order.</summary>
    /// <param name="stored">Stored parts of the cell.</param>
    public static IReadOnlyList<decimal?> Values(IReadOnlyList<CellPermitPart> stored)
    {
        var values = new decimal?[stored.Count == 0 ? 0 : stored.Max(p => p.PartNo)];
        foreach (var part in stored)
        {
            values[part.PartNo - 1] = part.ValueNumeric;
        }

        return values;
    }
}
