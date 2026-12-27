using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>Planner, part F82: the new version stops the submission of numbers the old one only warned about.</summary>
public static partial class VersionMigrationPlanner
{
    /// <summary>
    /// Kind of a report item: numbers outside the limits of their unit begin to stop the submission. The path is the sheets with units;
    /// there is no count, as it would take every cell of every document.
    /// </summary>
    public const string UnitLimitsEnforcedKind = "UnitLimitsEnforced";

    private static IEnumerable<VersionMigrationItem> EnforcedUnitLimits(TemplateVersionSnapshot source, TemplateVersionSnapshot target)
    {
        if (source.EnforcesUnitLimits || !target.EnforcesUnitLimits)
        {
            yield break;
        }

        var sheets = Live(target.Sheets)
            .Where(s => Live(s.Tables).Any(t => Live(t.Columns).Any(c => c.UnitId is not null) || Live(t.Rows).Any(r => r.UnitId is not null)))
            .Select(s => s.Code);
        var path = string.Join(", ", sheets);
        if (path.Length > 0)
        {
            yield return new VersionMigrationItem(path, UnitLimitsEnforcedKind, ChangeClass.Presentation, 0);
        }
    }
}
