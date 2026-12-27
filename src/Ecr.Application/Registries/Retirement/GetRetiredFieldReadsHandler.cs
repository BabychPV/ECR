using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries.Retirement;

/// <summary>What of the calculations of a month, or of the months of a year, reads a retired registry field.</summary>
/// <param name="Items">One entry for each reader and field; empty when no retired field is read.</param>
/// <param name="CanBringBack">The person who asks may bring a field back.</param>
/// <param name="MonthApproved">Every sheet is approved for the asked month; false for a year.</param>
public sealed record RetiredFieldReadsDto(IReadOnlyList<RetiredFieldReadDto> Items, bool CanBringBack, bool MonthApproved);

/// <summary>One calculation that reads one retired field.</summary>
/// <param name="ReaderName">Names of the reader, outermost first: sheet, table, column; or the methodology.</param>
/// <param name="FieldName">Field.</param>
/// <param name="RegistryName">Registry of the field.</param>
/// <param name="RetiredAt">When the field was retired.</param>
/// <param name="MayRead">The name of the field is computed in the text: it may read this field.</param>
/// <param name="PeriodKeys">The asked months that are calculated with this reader.</param>
public sealed record RetiredFieldReadDto(
    IReadOnlyList<LocalizedText> ReaderName, LocalizedText FieldName, LocalizedText RegistryName, DateTime RetiredAt, bool MayRead,
    IReadOnlyList<int> PeriodKeys);

/// <summary>
/// A month given back is calculated with the versions it had, and a field may have been retired while it was approved: entries
/// made since have no value of it. Nothing is refused and nothing is calculated differently; this is what the month is told.
/// </summary>
public sealed class GetRetiredFieldReadsHandler(
    IRegistryStore registries,
    IRegistryFieldReaderStore store,
    RegistryFieldReaders readers,
    IAccessDecisionService access,
    ICurrentUser currentUser,

    // The sheets of the document, for the months of a year; `null` - factories of tests.
    IDocumentStore? documents = null)
{
    /// <summary>Right to see a document.</summary>
    public const string Permission = "Document.View";

    /// <summary>
    /// Reads of retired fields by the calculations of one month, approved or not (asked before it is given back), or with
    /// <paramref name="year"/> of the months of its year that are not approved. Right <see cref="Permission"/>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="year">All unapproved months of the year of <paramref name="periodKey"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<RetiredFieldReadsDto> HandleAsync(long documentId, int periodKey, bool year, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        await Documents.DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, Permission, ct).ConfigureAwait(false);

        var canBringBack = PermissionCheck.IsGranted(profile, SaveRegistryDefinitionHandler.Permission)
                           && PermissionCheck.IsGranted(profile, PublishRegistryDefinitionHandler.Permission);
        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id);
        var retired = definitions.Values.Where(d => d.Fields.Any(f => f.IsRetired)).Select(d => d.Id).ToList();

        // Most installations retire nothing: they pay for this one question only.
        if (retired.Count == 0)
        {
            return new RetiredFieldReadsDto([], canBringBack, MonthApproved: false);
        }

        var all = await store.ListDocumentMonthsAsync(documentId, periodKey, year, ct).ConfigureAwait(false);
        var monthApproved = !year && all.Count > 0 && all[0].Approved;
        var months = all.Where(m => !year || !m.Approved).Select(m => m.Month).ToList();
        if (year)
        {
            var visible = await Documents.DocumentVisibility
                .VisiblePeriodsAsync(access, profile, documents, documentId, [.. months.Select(m => m.PeriodKey)], ct)
                .ConfigureAwait(false);
            months = [.. months.Where(m => visible.Contains(m.PeriodKey))];
        }

        if (months.Count == 0)
        {
            return new RetiredFieldReadsDto([], canBringBack, monthApproved);
        }

        var shapes = RegistryShapeCatalog.From([.. definitions.Values], new Dictionary<int, IReadOnlyList<Domain.Entities.Configuration.RegistryKeyDef>>());
        var reaching = definitions.Keys
            .Where(id => retired.Exists(r => RegistryFieldReads.MayReach(id, r, definitions))).ToList();
        var reads = await readers.ReadsOfMonthsAsync(months, reaching, shapes, ct).ConfigureAwait(false);

        // One entry for a reader and a field; a literal read says more than a computed one.
        var found = new Dictionary<(string Kind, int Id, int FieldId), (int RegistryId, bool MayRead, HashSet<int> Months)>();
        foreach (var (kind, id, list, of) in reads)
        {
            if (of.Count == 0)
            {
                continue;
            }

            foreach (var read in list)
            {
                foreach (var (registry, field) in RetiredFieldGuard.Walk(read, shapes, definitions))
                {
                    if (field is not { IsRetired: true } || RegistryAccess.IsDenied(profile, registry.Id))
                    {
                        continue;
                    }

                    var key = (kind, id, field.Id);
                    var mayRead = read.Path is null;
                    if (!found.TryGetValue(key, out var known))
                    {
                        known = (registry.Id, mayRead, []);
                    }

                    known.Months.UnionWith(of);
                    found[key] = (known.RegistryId, known.MayRead && mayRead, known.Months);
                }
            }
        }

        if (found.Count == 0)
        {
            return new RetiredFieldReadsDto([], canBringBack, monthApproved);
        }

        List<int> Of(string kind) => [.. found.Keys.Where(k => k.Kind == kind).Select(k => k.Id).Distinct()];
        var names = await store
            .ListReaderNamesAsync(
                Of(UsageKinds.TemplateFormula), Of(UsageKinds.ValidationRule), Of(UsageKinds.MethodologyFormula), ct)
            .ConfigureAwait(false);

        var items = found
            .Select(entry =>
            {
                var registry = definitions[entry.Value.RegistryId];
                var field = registry.Fields.Single(f => f.Id == entry.Key.FieldId);
                return new RetiredFieldReadDto(
                    names.TryGetValue((entry.Key.Kind, entry.Key.Id), out var name) ? name : [],
                    field.NameL10n, registry.NameL10n, field.RetiredAt!.Value, entry.Value.MayRead,
                    [.. entry.Value.Months.Order()]);
            })
            .OrderBy(i => i.RetiredAt)
            .ToList();

        return new RetiredFieldReadsDto(items, canBringBack, monthApproved);
    }
}
