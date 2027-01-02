using Ecr.Application.Registries.Flert;

namespace Ecr.Infrastructure.Persistence.Migrations;

/// <summary>
/// E05: the gas composition in the shape of its three registries, a column for every field. <c>rpt.usp_GenerateRegistryViews</c> builds the report view
/// of such a registry on them, so a report keeps its columns and reads what the page "Gas composition" stores.
/// </summary>
/// <remarks>A share has no entry in a registry: its <c>Id</c> is made of the version and the component, with a minus: it stays the same and is never the id of an entry.</remarks>
public static class GasCompositionViewSql
{
    /// <summary>Takes the views away.</summary>
    public const string Drop = "DROP VIEW IF EXISTS gas.v_StreamEntry, gas.v_CaseEntry, gas.v_CompositionEntry;";

    /// <summary>Streams.</summary>
    public const string Streams = $$"""
        CREATE VIEW gas.v_StreamEntry
        AS
        SELECT s.Id, s.Code, e.ValidFrom, e.ValidTo, CAST(1 AS bit) AS IsActive,
               CAST(s.StreamId AS decimal(34,16)) AS [{{FlertCompositionSchema.StreamLegacyId}}], s.Number AS [{{FlertCompositionSchema.StreamNumber}}],
               s.Name AS [{{FlertCompositionSchema.StreamName}}], s.IsOnshore AS [{{FlertCompositionSchema.StreamIsOnshore}}],
               s.IsSour AS [{{FlertCompositionSchema.StreamIsSour}}], s.IsHmb AS [{{FlertCompositionSchema.StreamIsHmb}}],
               s.HmbDoc AS [{{FlertCompositionSchema.StreamHmbDoc}}], CAST(s.StreamGroup AS decimal(34,16)) AS [{{FlertCompositionSchema.StreamGroup}}],
               s.IsHidden AS [{{FlertCompositionSchema.StreamExcludeInList}}]
          FROM gas.Stream AS s
          JOIN dic.RegistryEntry AS e ON e.Id = s.Id
         WHERE s.IsDeleted = 0;
        """;

    /// <summary>Versions of cases.</summary>
    public const string Cases = $$"""
        CREATE VIEW gas.v_CaseEntry
        AS
        SELECT v.Id, v.Code, v.ValidFrom, v.ValidTo, CAST(1 AS bit) AS IsActive,
               c.StreamId AS [{{FlertCompositionSchema.CaseStream}}], c.Name AS [{{FlertCompositionSchema.CaseName}}],
               v.TemperatureC AS [{{FlertCompositionSchema.CaseTemperature}}], v.DensityOp AS [{{FlertCompositionSchema.CaseDensityOp}}],
               v.MwHysys AS [{{FlertCompositionSchema.CaseMwHysys}}], v.Z AS [{{FlertCompositionSchema.CaseZ}}],
               v.RuleParse AS [{{FlertCompositionSchema.CaseRuleParse}}], CAST(v.LegacyTypeId AS decimal(34,16)) AS [{{FlertCompositionSchema.CaseLegacyTypeId}}],
               CAST(v.LegacyCompositionId AS decimal(34,16)) AS [{{FlertCompositionSchema.CaseLegacyCompositionId}}],
               v.SourceAliases AS [{{FlertCompositionSchema.CaseFlertAliases}}], v.NoComposition AS [{{FlertCompositionSchema.CaseNoComposition}}]
          FROM gas.CompositionVersion AS v
          JOIN gas.[Case] AS c ON c.Id = v.CaseId
         WHERE v.IsDeleted = 0;
        """;

    /// <summary>Shares of components.</summary>
    public const string Shares = $$"""
        CREATE VIEW gas.v_CompositionEntry
        AS
        SELECT -(CAST(w.VersionId AS bigint) * 2147483648 + w.ComponentEntryId) AS Id, CAST(CONCAT(v.Code, N'_', k.Code) AS nvarchar(200)) AS Code, CAST(NULL AS date) AS ValidFrom, CAST(NULL AS date) AS ValidTo,
               CAST(1 AS bit) AS IsActive,
               w.VersionId AS [{{FlertCompositionSchema.RowCase}}], w.ComponentEntryId AS [{{FlertCompositionSchema.RowComponent}}],
               w.MolPct AS [{{FlertCompositionSchema.RowMolPct}}]
          FROM gas.CompositionValue AS w
          JOIN gas.CompositionVersion AS v ON v.Id = w.VersionId AND v.IsDeleted = 0
          JOIN dic.RegistryEntry AS k ON k.Id = w.ComponentEntryId;
        """;
}
