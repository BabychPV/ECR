// src/Ecr.Application/Workflow/OtherSheetRegistryNumbers.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Expressions.Binding;

namespace Ecr.Application.Workflow;

/// <summary>
/// Whether a formula of a sheet reads a number of another sheet that was calculated from a registry as it was before its last change.
/// A submission calculates the formulas of its own sheet and reads the others as they are stored, so such a number would be submitted.
/// </summary>
/// <remarks>
/// One object per document and month: the freshness of the month is asked once for all its sheets, and only when a sheet reads a formula of
/// another one. The graph of the version comes from the cache. Reads of other months are not followed.
/// </remarks>
/// <param name="methodologies">Freshness of the month.</param>
/// <param name="versions">Formula graph and the registries of the formulas.</param>
/// <param name="snapshot">Structure of the version.</param>
/// <param name="templateVersionId">Version.</param>
/// <param name="documentId">Document.</param>
/// <param name="periodKey">Month.</param>
public sealed class OtherSheetRegistryNumbers(
    IMethodologyStore methodologies, ITemplateVersionStore versions, TemplateVersionSnapshot snapshot, int templateVersionId,
    long documentId, int periodKey)
{
    private static readonly HashSet<int> None = [];

    private ILookup<int, (FormulaDef Formula, int SheetDefId)>? _formulasByTable;
    private ILookup<int, FormulaDependency>? _reads;
    private (HashSet<int> Reading, HashSet<int> LeftOut)? _changed;

    /// <summary>Whether the sheet reads such a number, directly or through other formulas.</summary>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> AreReadOldByAsync(int sheetDefId, CancellationToken ct)
    {
        _formulasByTable ??= snapshot.Sheets
            .SelectMany(s => s.Tables.Where(t => !t.IsDeleted)
                .SelectMany(t => t.Formulas.Where(f => !f.IsDeleted).Select(f => (Table: t.Id, Entry: (Formula: f, SheetDefId: s.Id)))))
            .ToLookup(x => x.Table, x => x.Entry);
        if (!_formulasByTable.SelectMany(t => t).Any(f => f.SheetDefId == sheetDefId))
        {
            return false;
        }

        _reads ??= (await versions.ListFormulaDependenciesAsync(templateVersionId, ct).ConfigureAwait(false) ?? [])
            .Where(d => d is { DependsOnKind: DependencyExtractor.KindCell, FormulaDefId: not null, TableDefId: not null })
            .ToLookup(d => d.FormulaDefId!.Value);
        if (ReadThroughOtherSheets(sheetDefId, None).Count == 0)
        {
            return false;
        }

        var (reading, leftOut) = _changed ??= await ChangedAsync(ct).ConfigureAwait(false);
        return reading.Count > 0 && !leftOut.Contains(sheetDefId) && ReadThroughOtherSheets(sheetDefId, leftOut).Overlaps(reading);
    }

    /// <summary>
    /// The formulas that read a registry changed since the month was calculated, and the sheets no recalculation touches: the approved
    /// ones keep their numbers, the ones the document does not have hold none.
    /// </summary>
    private async Task<(HashSet<int> Reading, HashSet<int> LeftOut)> ChangedAsync(CancellationToken ct)
    {
        var month = await Documents.Issues.SheetMonthState
            .FreshnessAsync(methodologies, documentId, periodKey, tableDefIds: null, ct).ConfigureAwait(false);
        string[] codes = [.. (month?.ChangedRegistryCodes ?? []).Where(c => c.Length > 0)];
        if (codes.Length == 0)
        {
            return ([], []);
        }

        var reading = await versions.ListFormulasReadingRegistriesAsync(templateVersionId, codes, ct).ConfigureAwait(false) ?? [];
        return (
            [.. reading],
            [.. snapshot.Sheets.Select(s => s.Id)
                .Where(id => month!.ApprovedSheets.Contains(id) || month.IncludedSheets?.Contains(id) == false)]);
    }

    /// <summary>The formulas the sheet reads on a way that goes through another sheet.</summary>
    private HashSet<int> ReadThroughOtherSheets(int sheetDefId, HashSet<int> leftOut)
    {
        var seen = new HashSet<(int FormulaId, bool Through)>();
        var next = new Queue<(int FormulaId, bool Through)>();
        foreach (var (formula, _) in _formulasByTable!.SelectMany(t => t).Where(f => f.SheetDefId == sheetDefId))
        {
            next.Enqueue((formula.Id, false));
        }

        while (next.TryDequeue(out var reader))
        {
            foreach (var read in _reads![reader.FormulaId])
            {
                foreach (var (formula, sheet) in _formulasByTable![read.TableDefId!.Value])
                {
                    if (leftOut.Contains(sheet)
                        || (read.ColumnDefId is { } column && formula.ColumnDefId is { } own && column != own))
                    {
                        continue;
                    }

                    var found = (formula.Id, Through: reader.Through || sheet != sheetDefId);
                    if (seen.Add(found))
                    {
                        next.Enqueue(found);
                    }
                }
            }
        }

        return [.. seen.Where(f => f.Through).Select(f => f.FormulaId)];
    }
}
