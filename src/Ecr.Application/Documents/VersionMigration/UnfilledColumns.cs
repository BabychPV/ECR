// src/Ecr.Application/Documents/VersionMigration/UnfilledColumns.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>Point 61: the computed columns of a version that neither a formula nor a rollup nor a methodology fills.</summary>
public static class UnfilledColumns
{
    /// <summary>
    /// Without a column that has no formula nothing is asked of the database, and the answer is good for the revision; a binding or a relation may change
    /// without a new one, so then it is kept for the short time.
    /// </summary>
    /// <param name="metadata">Cache of the versions.</param>
    /// <param name="fillers">Knows the rollups and the methodologies.</param>
    /// <param name="snapshot">The version.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyList<ColumnWithoutFormula>> OfAsync(
        IMetadataCache metadata, IFormulaOverrideStore fillers, TemplateVersionSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(fillers);
        ArgumentNullException.ThrowIfNull(snapshot);
        var found = await metadata
            .GetDerivedAsync(
                snapshot.TemplateVersionId, "p61-columns-without-formula",
                async token => ColumnsWithoutFormula.In(snapshot) is { Count: > 0 } columns
                    ? new Answer(await fillers.WithoutFillerAsync(columns, token).ConfigureAwait(false), HaveAllFormulas: false)
                    : new Answer([], HaveAllFormulas: true),
                ct, shortLived: answer => !answer.HaveAllFormulas)
            .ConfigureAwait(false);
        return found.Columns;
    }

    private sealed record Answer(IReadOnlyList<ColumnWithoutFormula> Columns, bool HaveAllFormulas);
}
