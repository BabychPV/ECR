// src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Versions.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// A version published since the approval: the approved number was made by the version that was valid for the month then. The month is marked when
/// another version, of the methodology or of a library it imports, is valid for it now.
/// </content>
/// <remarks>
/// The versions are compared, not their texts: a version has its own constants and coefficients too, so an equal text does not mean an equal
/// number. A new version that gives the same number is a mark too many.
/// </remarks>
internal static partial class ApprovedReadsMark
{
    /// <summary>The versions a period can be calculated with: a deprecated one stays valid for its periods.</summary>
    private static string InForce => $"IN ({(byte)TemplateVersionStatus.Published}, {(byte)TemplateVersionStatus.Deprecated})";

    /// <summary>A version with one of its imports, or with none.</summary>
    internal sealed record VersionInForce(
        int MethodologyId, int Id, string Version, DateOnly EffectiveFrom, DateTime? PublishedAt, int? ImportedMethodologyId, string Code,
        string Name);

    /// <summary>The versions of the methodologies and of everything they import; the loop ends when a round brings nothing new.</summary>
    private static string VersionsSql => $"""
        DECLARE @m TABLE (Id int NOT NULL PRIMARY KEY, Round int NOT NULL);
        INSERT INTO @m (Id, Round) SELECT DISTINCT CAST(j.[value] AS int), 0 FROM OPENJSON(@methodologies) AS j;
        DECLARE @round int = 0, @added int = 1;
        WHILE @added > 0
        BEGIN
            INSERT INTO @m (Id, Round)
            SELECT DISTINCT i.ImportedMethodologyId, @round + 1
              FROM @m AS m
              JOIN calc.MethodologyVersion AS v ON v.MethodologyId = m.Id
              JOIN calc.MethodologyImport AS i ON i.MethodologyVersionId = v.Id
             WHERE m.Round = @round AND NOT EXISTS (SELECT 1 FROM @m AS k WHERE k.Id = i.ImportedMethodologyId);
            SET @added = @@ROWCOUNT;
            SET @round = @round + 1;
        END;

        SELECT v.MethodologyId, v.Id, v.Version, v.EffectiveFrom, v.PublishedAt, i.ImportedMethodologyId, o.Code, o.NameL10n AS Name
          FROM @m AS m
          JOIN calc.Methodology AS o ON o.Id = m.Id
          JOIN calc.MethodologyVersion AS v ON v.MethodologyId = m.Id
          LEFT JOIN calc.MethodologyImport AS i ON i.MethodologyVersionId = v.Id
         WHERE v.EffectiveFrom IS NOT NULL AND v.Status {InForce};
        """;

    /// <summary>What decides which version a month is calculated with.</summary>
    /// <param name="Versions">Versions in force by methodology.</param>
    /// <param name="Ends">Last day of each approved month: the day that chooses the version.</param>
    /// <param name="Year">Template versions with the months in columns.</param>
    internal sealed record Published(
        ILookup<int, VersionInForce> Versions, IReadOnlyDictionary<int, DateOnly> Ends, IReadOnlySet<int> Year)
    {
        /// <summary>The methodologies and libraries another version of which is valid now than at the approval; empty - the versions are the same.</summary>
        public IReadOnlyList<ApprovedVersionChange> Of(Target target, VersionReads version)
        {
            if (!Ends.TryGetValue(target.PeriodKey, out var end))
            {
                return [];
            }

            var month = new PeriodKey(target.PeriodKey).Sequence;
            var tables = version.Tables.Where(t => t.SheetDefId == target.SheetDefId).Select(t => t.Id).ToHashSet();

            // In a year a month column holds the number of its own month: the methodology of March's column has no number in January.
            var otherMonths = Year.Contains(target.TemplateVersionId)
                ? version.Columns.Where(c => c is { IsMonthColumn: true, MonthNumber: { } of } && of != month).Select(c => c.Id).ToHashSet()
                : [];
            var changed = new Dictionary<int, ApprovedVersionChange>();
            foreach (var methodologyId in version.Bound
                         .Where(b => tables.Contains(b.TableDefId) && !otherMonths.Contains(b.ColumnDefId))
                         .Select(b => b.MethodologyId)
                         .Distinct())
            {
                foreach (var now in ValidNow(methodologyId, end))
                {
                    // Of the methodology itself, imported at the approval or not: a library that only the new version imports has not changed.
                    var before = Newest(now.MethodologyId, end, target.Since)?.First();
                    if (before?.Id != now.Id && now.PublishedAt is { } published)
                    {
                        // The moment goes into the answer: SQL returns it without a kind.
                        changed[now.MethodologyId] = new ApprovedVersionChange(
                            now.MethodologyId, now.Code, LocalizedText.FromJson(now.Name), before?.Version, now.Version,
                            DateTime.SpecifyKind(published, DateTimeKind.Utc));
                    }
                }
            }

            return [.. changed.Values];
        }

        /// <summary>The version of one methodology a month is calculated with, among those published up to a moment, with its imports.</summary>
        private IGrouping<int, VersionInForce>? Newest(int methodologyId, DateOnly end, DateTime? until)
            => Versions[methodologyId]
                .Where(v => v.EffectiveFrom <= end && !(v.PublishedAt > until))
                .GroupBy(v => v.Id)
                .OrderByDescending(g => new MethodologyVersionKey(g.First().EffectiveFrom, g.First().Version, g.Key), MethodologyVersionKey.Currency)
                .FirstOrDefault();

        /// <summary>The versions a month is calculated with now, libraries included.</summary>
        private List<VersionInForce> ValidNow(int methodologyId, DateOnly end)
        {
            var valid = new List<VersionInForce>();
            var seen = new HashSet<int> { methodologyId };
            var next = new Queue<int>([methodologyId]);
            while (next.TryDequeue(out var id))
            {
                var newest = Newest(id, end, until: null);
                if (newest is null)
                {
                    continue;
                }

                valid.Add(newest.First());
                foreach (var imported in newest.Select(v => v.ImportedMethodologyId).OfType<int>().Where(seen.Add))
                {
                    next.Enqueue(imported);
                }
            }

            return valid;
        }
    }

    /// <summary>
    /// What the marks of one month say together. Sheets approved at different moments may stand for different versions of one methodology: each
    /// pair of versions is told once.
    /// </summary>
    internal static ApprovedReadsCause CauseOf(IReadOnlyCollection<Live> marks)
    {
        var changes = marks
            .SelectMany(m => m.Versions ?? [])
            .DistinctBy(v => (v.MethodologyId, v.ApprovedVersion, v.Version))
            .OrderBy(v => v.Code, StringComparer.Ordinal)
            .ThenBy(v => v.ApprovedVersion, StringComparer.Ordinal)
            .ToList();
        return new ApprovedReadsCause(marks.Any(m => m.Versions is null), [.. changes.Take(ApprovedReadsCause.MaxVersions)], changes.Count);
    }

    private static async Task<Published> VersionsAsync(
        EcrDbContext db, long documentId, List<Target> targets, Dictionary<int, VersionReads> templates, CancellationToken ct)
    {
        var ids = templates.Keys.ToList();
        var keys = targets.Select(t => t.PeriodKey).Distinct().ToList();
        var bound = templates.Values.SelectMany(v => v.Bound).Select(b => b.MethodologyId).Distinct();
        var versions = await db.Database
            .SqlQueryRaw<VersionInForce>(VersionsSql, new SqlParameter("@methodologies", JsonSerializer.Serialize(bound)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var ends = await db.Periods
            .AsNoTracking()
            .Where(p => keys.Contains(p.PeriodKeyValue) && db.Documents.Any(d => d.Id == documentId && d.ProjectId == p.ProjectId))
            .ToDictionaryAsync(p => p.PeriodKeyValue, p => p.PeriodEnd, ct)
            .ConfigureAwait(false);
        var year = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => ids.Contains(v.Id) && v.Layout == TemplateLayout.YearWithMonthColumns)
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new Published(versions.ToLookup(v => v.MethodologyId), ends, year.ToHashSet());
    }
}
