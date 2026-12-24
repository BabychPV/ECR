using Ecr.Application.Calculations.RegistryReads;
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-methodology-substance-registry-use: registries a methodology version uses WITHOUT naming them in a formula or a script. The
/// single definition of the rule, shared by the publication (<see cref="RegistryUseStore"/>) and the start-up backfill
/// (<see cref="MethodologyRegistryUseBackfill"/>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Substances"/>: registries of the version's substances (<c>calc.MethodologySubstance</c>: the substance code goes into
/// <c>CURRENT_SUBSTANCE()</c> and the output names) and of the entries its constants are narrowed to. <see cref="RowFilter"/>: the
/// registry of the row activity filter (<c>calc.Methodology.RowActivityFilter</c>, "REGISTRY:ENTRY", resolved by code on each run).
/// </para>
/// <para>
/// The sources are written to <c>cfg.RegistryUse.FormulaCode</c>. The parentheses keep them apart from formula codes: an
/// <c>EcrCode</c> cannot contain them.
/// </para>
/// </remarks>
public static class MethodologyImplicitRegistryUses
{
    /// <summary>Source of the use: substances of the version and entries its constants are narrowed to.</summary>
    public const string Substances = "(substances)";

    /// <summary>Source of the use: row activity filter of the methodology.</summary>
    public const string RowFilter = "(row filter)";

    /// <summary>
    /// SQL condition on <c>cfg.RegistryUse AS r</c>: a record of a use nobody named. It only repeats a reference that exists in its own
    /// right (a substance, a constant, the filter of a methodology, a lookup column or field, the text of a library). Never UNKNOWN: the
    /// column allows NULL, and <c>NOT</c> of this condition decides what is reported before a registry is deleted.
    /// </summary>
    internal const string IsImplicitSql =
        $"(r.SourceKind = 1 AND r.FormulaCode IS NOT NULL AND r.FormulaCode LIKE N'{RegistryReadReasons.Mark}%')";

    /// <summary>
    /// Only uses named in a formula, a rule or a script. For readers that REFUSE an action or start one because a registry value is
    /// read: a substance list or a row filter reads none, and the other reasons (<see cref="RegistryReadReasons"/>) refused nothing before
    /// they were recorded.
    /// </summary>
    /// <param name="uses">Records of <c>cfg.RegistryUse</c>.</param>
    public static IQueryable<RegistryUse> Named(this IQueryable<RegistryUse> uses)
        => uses.Where(u => u.FormulaCode == null || !EF.Functions.Like(u.FormulaCode, RegistryReadReasons.Mark + "%"));

    /// <summary>Derived table <c>i (MethodologyVersionId, Source, RegistryDefId)</c> of published versions, for the backfill.</summary>
    internal const string PublishedVersionsSql = $"""
        (SELECT s.MethodologyVersionId, N'{Substances}' AS Source, e.RegistryDefId
           FROM calc.MethodologySubstance AS s
           JOIN dic.RegistryEntry AS e ON e.Id = s.SubstanceEntryId
         UNION
         SELECT c.MethodologyVersionId, N'{Substances}', e.RegistryDefId
           FROM calc.MethodologyConstant AS c
           JOIN dic.RegistryEntry AS e ON e.Id = c.SubstanceEntryId
         UNION
         SELECT fv.Id, N'{RowFilter}', rd.Id
           FROM calc.Methodology AS m
           JOIN calc.MethodologyVersion AS fv ON fv.MethodologyId = m.Id
           JOIN cfg.RegistryDef AS rd ON rd.Code = {FilterRegistrySql}
        ) AS i
        """;

    /// <summary>
    /// Recorded uses of one version (<c>Id &gt; 0</c>) and the implicit uses it must have (<c>Id &lt; 0</c>) in one read, as
    /// <c>cfg.RegistryUse</c> rows. <c>{0}</c> - version; <c>{1}</c>/<c>{2}</c> - JSON arrays of substances the same save adds
    /// (entry ids) and removes (row ids): a script publication replaces them before the save. Every published version of an imported library
    /// counts, not only the one in effect on the version's date: a later month calculates with a later one.
    /// </summary>
    internal const string OfVersionSql = $$"""
        SELECT u.Id, u.SourceKind, u.SourceId, u.FormulaCode, u.RegistryDefId, u.FieldPath
          FROM cfg.RegistryUse AS u
         WHERE u.SourceKind = 1 AND u.SourceId = {0}
        UNION ALL
        SELECT -ROW_NUMBER() OVER (ORDER BY i.Source, i.RegistryDefId), CAST(1 AS tinyint), {0}, i.Source, i.RegistryDefId, NULL
          FROM (SELECT N'{{Substances}}' AS Source, e.RegistryDefId
                  FROM calc.MethodologySubstance AS s
                  JOIN dic.RegistryEntry AS e ON e.Id = s.SubstanceEntryId
                 WHERE s.MethodologyVersionId = {0}
                   AND s.Id NOT IN (SELECT CAST(j.value AS int) FROM OPENJSON({2}) AS j)
                UNION
                SELECT N'{{Substances}}', e.RegistryDefId
                  FROM OPENJSON({1}) AS j
                  JOIN dic.RegistryEntry AS e ON e.Id = CAST(j.value AS int)
                UNION
                SELECT N'{{Substances}}', e.RegistryDefId
                  FROM calc.MethodologyConstant AS c
                  JOIN dic.RegistryEntry AS e ON e.Id = c.SubstanceEntryId
                 WHERE c.MethodologyVersionId = {0}
                UNION
                SELECT N'{{RowFilter}}', rd.Id
                  FROM calc.MethodologyVersion AS fv
                  JOIN calc.Methodology AS m ON m.Id = fv.MethodologyId
                  JOIN cfg.RegistryDef AS rd ON rd.Code = {{FilterRegistrySql}}
                 WHERE fv.Id = {0}
                UNION
                SELECT N'{{RegistryReadReasons.Library}}', lu.RegistryDefId
                  FROM calc.MethodologyImport AS mi
                  JOIN calc.MethodologyVersion AS lv ON lv.MethodologyId = mi.ImportedMethodologyId AND lv.Status <> 0
                  JOIN cfg.RegistryUse AS lu ON lu.SourceKind = 1 AND lu.SourceId = lv.Id
                 WHERE mi.MethodologyVersionId = {0}) AS i
        """;

    /// <summary>Registry code of <c>m.RowActivityFilter</c>; <c>NULL</c> - no filter.</summary>
    private const string FilterRegistrySql = "LEFT(m.RowActivityFilter, CHARINDEX(N':', m.RowActivityFilter + N':') - 1)";
}
