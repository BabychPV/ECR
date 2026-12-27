using System.Text.RegularExpressions;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Evaluation;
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
    private const string CaseInsensitive = "Latin1_General_100_CI_AS";

    private static readonly Regex FieldCall = new(
        $@"\b{RegistryForms.Field}\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Literal = new("^\\s*(?:'[^']*'|\"[^\"]*\")\\s*$", RegexOptions.CultureInvariant);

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

    /// <summary>
    /// Records the registries behind reference fields that were just saved. The uses of a version are written at its publication, from the fields of
    /// that day; a path the text works out can go through a new field at once, and a change of the registry behind it would mark nothing until
    /// the night. A path written in the text cannot: its publication refuses a field that is not there.
    /// </summary>
    /// <remarks>
    /// Everything the new registry refers to in turn is recorded too, as at the publication. Which version works a path out is read from the text,
    /// not compiled: a doubt marks a month too much, never one too few.
    /// </remarks>
    /// <param name="db">Context, inside the transaction that saves the fields.</param>
    /// <param name="fields">Fields that refer to a registry, new or pointed to another one.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task RecordReferencesAsync(EcrDbContext db, IReadOnlyList<RegistryFieldDef> fields, CancellationToken ct)
    {
        if (fields.Count == 0)
        {
            return;
        }

        var formulas = (await db.FormulaDefs.AsNoTracking()
                .Where(f => !f.IsDeleted && EF.Functions.Collate(f.Expression, CaseInsensitive).Contains(RegistryForms.Field))
                .Select(f => new { f.Id, f.Expression })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(f => WorksPathOut(f.Expression)).Select(f => f.Id).ToHashSet();
        var versions = await VersionsWorkingPathOutAsync(db, ct).ConfigureAwait(false);
        if (formulas.Count == 0 && versions.Count == 0)
        {
            return;
        }

        var references = (await db.RegistryFieldDefs.AsNoTracking()
                .Where(f => f.DataType == CellDataType.Lookup && f.RefRegistryDefId != null)
                .Select(f => new { f.RegistryDefId, Target = f.RefRegistryDefId!.Value })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(f => f.RegistryDefId, f => f.Target);

        // Only those that read the registry with the new field: any registry on the way to it is recorded already.
        var owners = fields.Select(f => f.RegistryDefId).Distinct().ToList();
        var uses = await db.RegistryUses.AsNoTracking()
            .Where(u => u.SourceKind != RegistryUse.RegistryRuleSource
                        && db.RegistryUses.Any(o => o.SourceKind == u.SourceKind && o.SourceId == u.SourceId && owners.Contains(o.RegistryDefId)))
            .Select(u => new { u.SourceKind, u.SourceId, u.RegistryDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var source in uses.GroupBy(u => (u.SourceKind, u.SourceId)))
        {
            var ofTemplate = source.Key.SourceKind == RegistryUse.TemplateFormulaSource;
            if (!(ofTemplate ? formulas : versions).Contains(source.Key.SourceId))
            {
                continue;
            }

            var known = source.Select(u => u.RegistryDefId).ToHashSet();
            List<int> reached = [.. fields.Where(f => known.Contains(f.RegistryDefId)).Select(f => f.RefRegistryDefId!.Value).Distinct()];
            var seen = reached.ToHashSet();
            for (var i = 0; i < reached.Count; i++)
            {
                reached.AddRange(references[reached[i]].Where(seen.Add));
            }

            db.RegistryUses.AddRange(reached.Where(known.Add).Select(registry => ofTemplate
                ? RegistryUse.ForTemplateFormula(source.Key.SourceId, registry, fieldPath: null)
                : RegistryUse.ForMethodologyFormula(source.Key.SourceId, RegistryReadReasons.ThroughRegistry, registry, fieldPath: null)));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Published versions with a path that is worked out in their own text or in that of a library they import.</summary>
    private static async Task<HashSet<int>> VersionsWorkingPathOutAsync(EcrDbContext db, CancellationToken ct)
    {
        var texts = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.Status != TemplateVersionStatus.Draft && v.ScriptText != null
                        && EF.Functions.Collate(v.ScriptText, CaseInsensitive).Contains(RegistryForms.Field))
            .Select(v => new { v.Id, v.MethodologyId, Text = v.ScriptText! })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        texts.AddRange(await (
                from f in db.MethodologyFormulas.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on f.MethodologyVersionId equals v.Id
                where v.Status != TemplateVersionStatus.Draft
                      && EF.Functions.Collate(f.Expression, CaseInsensitive).Contains(RegistryForms.Field)
                select new { v.Id, v.MethodologyId, Text = f.Expression })
            .ToListAsync(ct)
            .ConfigureAwait(false));
        texts.AddRange(await (
                from r in db.MethodologyCategoryRules.AsNoTracking()
                join v in db.MethodologyVersions.AsNoTracking() on r.MethodologyVersionId equals v.Id
                where v.Status != TemplateVersionStatus.Draft
                      && EF.Functions.Collate(r.Expression, CaseInsensitive).Contains(RegistryForms.Field)
                select new { v.Id, v.MethodologyId, Text = r.Expression })
            .ToListAsync(ct)
            .ConfigureAwait(false));

        var working = texts.Where(t => WorksPathOut(t.Text)).ToList();
        var found = working.Select(t => t.Id).ToHashSet();
        foreach (var methodologyId in working.Select(t => t.MethodologyId).Distinct())
        {
            found.UnionWith((await RegistryUseStore.ImportersOfAsync(db, methodologyId, ct).ConfigureAwait(false)).Keys);
        }

        return found;
    }

    /// <summary>A read of a field whose path is not one text in quotes.</summary>
    internal static bool WorksPathOut(string text)
        => FieldCall.Matches(text).Any(call => !HasWrittenPath(text, call.Index + call.Length));

    /// <summary>The last argument of the call that starts here is a text in quotes. A call whose end is not found has none.</summary>
    private static bool HasWrittenPath(string text, int start)
    {
        var depth = 0;
        var argument = -1;
        char? quote = null;
        for (var i = start; i < text.Length; i++)
        {
            var symbol = text[i];
            if (quote is not null)
            {
                quote = symbol == quote ? null : quote;
                continue;
            }

            switch (symbol)
            {
                case '\'' or '"':
                    quote = symbol;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' when depth == 0:
                    return argument >= 0 && Literal.IsMatch(text[argument..i]);
                case ')' or ']' or '}':
                    depth--;
                    break;
                case ',' or ';' when depth == 0:
                    argument = i + 1;
                    break;
            }
        }

        return false;
    }
}
