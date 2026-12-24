using System.Text.RegularExpressions;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-registry-use-complete: a script may name a registry that does not exist yet - its publication accepts that and has nothing to record. When
/// the registry is created, every published version whose script names it gets the use, in the same transaction: otherwise its first entries
/// would change the results of the script and mark no month out of date.
/// </summary>
/// <remarks>
/// A formula of a methodology or a template cannot get here: its publication refuses an unknown registry (<c>expr.registryUnknown</c>).
/// The text is searched, not compiled: a name that stands only in a comment marks a month too much, never one too few. Called by
/// <see cref="UnitOfWork"/>, the one way every creator of a registry takes.
/// </remarks>
internal static class RegistryArrivalUses
{
    /// <summary>Records the uses of registries that were just saved.</summary>
    /// <param name="db">Context, inside the transaction that creates the registries.</param>
    /// <param name="created">The registries, with their ids.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task RecordAsync(EcrDbContext db, IReadOnlyList<RegistryDef> created, CancellationToken ct)
    {
        foreach (var registry in created)
        {
            var code = registry.Code;
            var candidates = await db.MethodologyVersions.AsNoTracking()
                .Where(v => v.Status != TemplateVersionStatus.Draft && v.ScriptText != null
                            && EF.Functions.Collate(v.ScriptText, "Latin1_General_100_CI_AS").Contains(code))
                .Select(v => new { v.Id, v.MethodologyId, v.ScriptText })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                continue;
            }

            // A longer code that contains this one is another registry.
            var name = new Regex(
                $"(?<![A-Za-z0-9_]){Regex.Escape(code)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var naming = candidates.Where(v => name.IsMatch(v.ScriptText!)).ToList();
            foreach (var version in naming)
            {
                // With a mark: a named use would change the composition of the calculation subjects and queue their months.
                db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(version.Id, RegistryReadReasons.NamedEarlier, registry.Id, fieldPath: null));
            }

            if (naming.Count > 0)
            {
                // Saved before the importers are looked up: a version that names the registry itself is not recorded twice.
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            foreach (var methodologyId in naming.Select(v => v.MethodologyId).Distinct())
            {
                await new RegistryUseStore(db).AddImporterUsesAsync(methodologyId, [registry.Id], readsCallerEntries: false, ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }
    }
}
