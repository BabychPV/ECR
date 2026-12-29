// src/Ecr.Infrastructure/Persistence/MethodologyTableColumns.cs
using System.Collections.Concurrent;
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F338.1: which columns the scripts of methodologies take from the tables they read by name, from their texts (<see cref="ScriptTableColumns"/>). What
/// is not known stands for the whole table.
/// </summary>
internal static class MethodologyTableColumns
{
    /// <summary>
    /// The columns by version and hash of its text. The text of a published version does not change; with the hash another text is another entry anyway.
    /// </summary>
    private static readonly ConcurrentDictionary<(int VersionId, string Hash), ScriptTableTakes?> Known = new();

    /// <summary>Texts remembered at most; then it starts anew, and a text is compiled once more.</summary>
    private const int MaxKnown = 2_000;

    /// <summary>The columns by version and table.</summary>
    /// <param name="db">Context.</param>
    /// <param name="versions">Versions with the hash of their text, <see cref="Convert.ToHexString(byte[])"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>No command when every text is known.</remarks>
    public static async Task<Dictionary<int, ScriptTableTakes?>> OfVersionsAsync(
        EcrDbContext db, IEnumerable<(int VersionId, string Hash)> versions, CancellationToken ct)
    {
        var found = new Dictionary<int, ScriptTableTakes?>();
        var missing = new Dictionary<int, string>();
        foreach (var version in versions)
        {
            if (Known.TryGetValue(version, out var known))
            {
                found[version.VersionId] = known;
            }
            else
            {
                missing[version.VersionId] = version.Hash;
            }
        }

        if (missing.Count == 0)
        {
            return found;
        }

        var texts = await IdPortions.ReadAsync(
                missing.Keys,
                portion => db.MethodologyVersions
                    .AsNoTracking()
                    .Where(v => portion.Contains(v.Id))
                    .Join(
                        db.Methodologies, v => v.MethodologyId, m => m.Id,
                        (v, m) => new { v.Id, v.ScriptText, v.NumericMode, IsLibrary = m.Kind == MethodologyKind.Library }),
                ct)
            .ConfigureAwait(false);
        if (Known.Count + texts.Count > MaxKnown)
        {
            Known.Clear();
        }

        foreach (var text in texts)
        {
            found[text.Id] = Known[(text.Id, missing[text.Id])] = ScriptTableColumns.TakenBy(text.ScriptText, text.NumericMode, text.IsLibrary);
        }

        return found;
    }

    /// <summary>The columns by methodology and table, of all its versions that are or were in use together.</summary>
    /// <param name="db">Context.</param>
    /// <param name="methodologyIds">Methodologies.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Dictionary<(int MethodologyId, string TableCode), IReadOnlySet<string>?>> OfMethodologiesAsync(
        EcrDbContext db, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        var recorded = await IdPortions.ReadAsync(
                methodologyIds,
                portion => db.MethodologyReadTables
                    .AsNoTracking()
                    .Join(
                        db.MethodologyVersions, r => r.MethodologyVersionId, v => v.Id,
                        (r, v) => new { v.MethodologyId, v.Id, v.Status, v.ScriptHash, r.TableCode })
                    .Where(v => portion.Contains(v.MethodologyId)
                                && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)),
                ct)
            .ConfigureAwait(false);
        var columns = await OfVersionsAsync(
                db, recorded.Where(r => r.ScriptHash is not null).Select(r => (r.Id, Convert.ToHexString(r.ScriptHash!))).Distinct(), ct)
            .ConfigureAwait(false);
        return recorded
            .GroupBy(r => (r.MethodologyId, TableCode: r.TableCode.ToUpperInvariant()))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var ofVersions = g.Select(r => Of(columns, r.Id, r.TableCode)).ToList();
                    return ofVersions.Contains(null)
                        ? null
                        : (IReadOnlySet<string>)ofVersions.SelectMany(c => c!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                });
    }

    /// <summary>What the version takes from the table; <c>null</c> - not known: any column of it.</summary>
    /// <param name="columns">Answer of <see cref="OfVersionsAsync"/>.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="tableCode">Code of the table.</param>
    public static IReadOnlySet<string>? Of(IReadOnlyDictionary<int, ScriptTableTakes?> columns, int versionId, string tableCode)
        => columns.GetValueOrDefault(versionId)?.Columns.GetValueOrDefault(tableCode);

    /// <summary>The columns the text of the version names, also when any other may matter; <c>null</c> - not known either.</summary>
    /// <param name="columns">Answer of <see cref="OfVersionsAsync"/>.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="tableCode">Code of the table.</param>
    public static IReadOnlySet<string>? NamedOf(IReadOnlyDictionary<int, ScriptTableTakes?> columns, int versionId, string tableCode)
        => columns.GetValueOrDefault(versionId)?.Named.GetValueOrDefault(tableCode);

    /// <summary>For which months the version takes a month column of the table; <c>null</c> - not known: any.</summary>
    /// <param name="columns">Answer of <see cref="OfVersionsAsync"/>.</param>
    /// <param name="versionId">Version.</param>
    /// <param name="tableCode">Code of the table.</param>
    /// <param name="name">Name of the column in the text.</param>
    public static MonthIndexes? MonthsOf(
        IReadOnlyDictionary<int, ScriptTableTakes?> columns, int versionId, string tableCode, string name)
        => columns.GetValueOrDefault(versionId)?.Months.GetValueOrDefault(tableCode)?.GetValueOrDefault(name);
}
