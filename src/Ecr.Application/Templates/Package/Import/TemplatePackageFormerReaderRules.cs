// src/Ecr.Application/Templates/Package/Import/TemplatePackageFormerReaderRules.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// integ-source-doc-reader-generic: a package exported before the source reader settings existed carries neither
/// <c>zeroInputMonthGivesZeroResults</c> nor <c>calculationTarget</c>. Its template was calculated by the former code rules, so they
/// are filled in on import - the same shape rules as the backfill of migration <c>SD01_SourceReaderConfig</c>.
/// </summary>
/// <remarks>
/// The marker is the table field: the export always writes it (<c>true</c> or <c>false</c>), so its absence means an older build.
/// A table that has the field is taken as it is: an explicit "off" and a row without a target stay so.
/// </remarks>
public static class TemplatePackageFormerReaderRules
{
    /// <summary>The version with the settings filled for tables that do not carry them.</summary>
    /// <param name="version">Version from the package.</param>
    public static TemplatePackageVersionDto Fill(TemplatePackageVersionDto version)
    {
        ArgumentNullException.ThrowIfNull(version);

        return version with
        {
            Sheets = [.. version.Sheets.Select(s => s with { Tables = [.. s.Tables.Select(Fill)] })],
        };
    }

    /// <summary>Tables the former rules change: without the settings in the package, and with a month column or a calculated row they fill.</summary>
    /// <param name="package">Version as it came in the package.</param>
    public static IReadOnlyList<string> AppliedTo(TemplatePackageVersionDto package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return
        [
            .. from sheet in package.Sheets
               from table in sheet.Tables
               where table.ZeroInputMonthGivesZeroResults is null
               let filled = Fill(table)
               where filled.ZeroInputMonthGivesZeroResults == true || !filled.Rows.SequenceEqual(table.Rows)
               select table.Code,
        ];
    }

    private static TemplatePackageTableDto Fill(TemplatePackageTableDto table)
        => table.ZeroInputMonthGivesZeroResults is not null
            ? table
            : table with
            {
                ZeroInputMonthGivesZeroResults = table.Columns.Any(c => c.IsMonthColumn && c.MonthNumber is not null),
                Rows = [.. table.Rows.Select(r => r with { CalculationTarget = r.CalculationTarget ?? TargetOf(r) })],
            };

    /// <summary>Former target of a calculated row: the key after its first inner <c>_</c>; none - <c>null</c>.</summary>
    private static string? TargetOf(TemplatePackageRowDto row)
    {
        if (row.RowKey is not { } key || !MonthColumnCalculatedRows.IsCalculated(row.CalculationRole ?? RowCalculationRole.None))
        {
            return null;
        }

        var cut = key.IndexOf('_', StringComparison.Ordinal);
        return cut > 0 && cut < key.Length - 1 ? key[(cut + 1)..] : null;
    }
}
