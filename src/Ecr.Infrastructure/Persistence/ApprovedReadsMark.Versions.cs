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
        int MethodologyId, int Id, string Version, DateOnly EffectiveFrom, DateTime? PublishedAt, int? ImportedMethodologyId);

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

        SELECT v.MethodologyId, v.Id, v.Version, v.EffectiveFrom, v.PublishedAt, i.ImportedMethodologyId
          FROM @m AS m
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
        /// <summary>When the first version that is valid now and was not at the approval was published; <c>null</c> - the versions are the same.</summary>
        public DateTime? Of(Target target, VersionReads version)
        {
            if (!Ends.TryGetValue(target.PeriodKey, out var end))
            {
                return null;
            }

            var month = new PeriodKey(target.PeriodKey).Sequence;
            var tables = version.Tables.Where(t => t.SheetDefId == target.SheetDefId).Select(t => t.Id).ToHashSet();

            // In a year a month column holds the number of its own month: the methodology of March's column has no number in January.
            var otherMonths = Year.Contains(target.TemplateVersionId)
                ? version.Columns.Where(c => c is { IsMonthColumn: true, MonthNumber: { } of } && of != month).Select(c => c.Id).ToHashSet()
                : [];
            DateTime? first = null;
            foreach (var methodologyId in version.Bound
                         .Where(b => tables.Contains(b.TableDefId) && !otherMonths.Contains(b.ColumnDefId))
                         .Select(b => b.MethodologyId)
                         .Distinct())
            {
                var then = ValidFor(methodologyId, end, target.Since);
                foreach (var at in ValidFor(methodologyId, end, until: null).Where(v => !then.ContainsKey(v.Key)).Select(v => v.Value))
                {
                    if (at is { } moment && !(moment >= first))
                    {
                        first = moment;
                    }
                }
            }

            return first;
        }

        /// <summary>The versions a month is calculated with, libraries included, among those published up to a moment.</summary>
        private Dictionary<int, DateTime?> ValidFor(int methodologyId, DateOnly end, DateTime? until)
        {
            var valid = new Dictionary<int, DateTime?>();
            var seen = new HashSet<int> { methodologyId };
            var next = new Queue<int>([methodologyId]);
            while (next.TryDequeue(out var id))
            {
                var newest = Versions[id]
                    .Where(v => v.EffectiveFrom <= end && !(v.PublishedAt > until))
                    .GroupBy(v => v.Id)
                    .OrderByDescending(g => new MethodologyVersionKey(g.First().EffectiveFrom, g.First().Version, g.Key), MethodologyVersionKey.Currency)
                    .FirstOrDefault();
                if (newest is null)
                {
                    continue;
                }

                valid[newest.Key] = newest.First().PublishedAt;
                foreach (var imported in newest.Select(v => v.ImportedMethodologyId).OfType<int>().Where(seen.Add))
                {
                    next.Enqueue(imported);
                }
            }

            return valid;
        }
    }

    /// <summary>What the marks of one month say together.</summary>
    internal static ApprovedReadsCause CauseOf(IReadOnlyCollection<Live> marks) => new(true, [], 0);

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
