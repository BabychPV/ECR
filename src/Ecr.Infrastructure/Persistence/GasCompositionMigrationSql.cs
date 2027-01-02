using Ecr.Application.Registries.Flert;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Data step of the migration <c>GAS02MoveCompositionData</c> (E05): streams, cases, versions and shares of components move from the registries with
/// the roles <c>gas.stream</c>, <c>gas.case</c> and <c>gas.composition</c> into the tables of the gas composition.
/// </summary>
/// <remarks>
/// The registries stay as they are: they are the history before the move and the way back. A second run moves only what isn't there yet. Streams and versions keep the id of their registry entry. What can't be
/// moved without a loss (a version without a stream or a name, two versions of a case from one day, a share without a component) stops the update and
/// is named; nothing is left out in silence. A record switched off in the registry wasn't read by a calculation, so a version comes over as deleted, a
/// share doesn't come over. Registries are found by their role and fields by the codes of the product; an installation without them moves nothing.
/// </remarks>
public static class GasCompositionMigrationSql
{
    /// <summary>The whole step.</summary>
    public const string Move = $$"""
        DECLARE @streams int = (SELECT Id FROM cfg.RegistryDef WHERE SystemRole = N'{{FlertCompositionSchema.StreamRole}}');
        DECLARE @cases int = (SELECT Id FROM cfg.RegistryDef WHERE SystemRole = N'{{FlertCompositionSchema.CaseRole}}');
        DECLARE @rows int = (SELECT Id FROM cfg.RegistryDef WHERE SystemRole = N'{{FlertCompositionSchema.CompositionRole}}');
        DECLARE @bad nvarchar(1800);

        CREATE TABLE #s (EntryId int NOT NULL PRIMARY KEY, Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, StreamId int NULL, Number nvarchar(4000) COLLATE DATABASE_DEFAULT NULL, Name nvarchar(4000) COLLATE DATABASE_DEFAULT NULL,
            IsOnshore bit NOT NULL, IsSour bit NOT NULL, IsHmb bit NOT NULL, HmbDoc nvarchar(4000) COLLATE DATABASE_DEFAULT NULL, StreamGroup int NULL, IsHidden bit NOT NULL, IsDeleted bit NOT NULL);
        INSERT INTO #s
        SELECT e.Id, e.Code, CAST(MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamLegacyId}}', v.ValueNumeric, NULL)) AS int), MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamNumber}}', v.ValueString, NULL)),
               MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamName}}', v.ValueString, NULL)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamIsOnshore}}' AND v.ValueBool = 1, 1, 0)),
               MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamIsSour}}' AND v.ValueBool = 1, 1, 0)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamIsHmb}}' AND v.ValueBool = 1, 1, 0)),
               MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamHmbDoc}}', v.ValueString, NULL)), CAST(MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamGroup}}', v.ValueNumeric, NULL)) AS int),
               IIF(e.IsActive = 0 OR MAX(IIF(f.Code = N'{{FlertCompositionSchema.StreamExcludeInList}}' AND v.ValueBool = 1, 1, 0)) = 1, 1, 0), e.IsDeleted
          FROM dic.RegistryEntry AS e
          LEFT JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id
          LEFT JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
         WHERE e.RegistryDefId = @streams AND NOT EXISTS (SELECT 1 FROM gas.Stream AS t WHERE t.Id = e.Id)
         GROUP BY e.Id, e.Code, e.IsActive, e.IsDeleted;

        CREATE TABLE #v (EntryId int NOT NULL PRIMARY KEY, Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, StreamEntryId int NULL, Name nvarchar(4000) COLLATE DATABASE_DEFAULT NULL, ValidFrom date NULL, ValidTo date NULL,
            TemperatureC decimal(34,16) NULL, DensityOp decimal(34,16) NULL, MwHysys decimal(34,16) NULL, Z decimal(34,16) NULL, RuleParse nvarchar(4000) COLLATE DATABASE_DEFAULT NULL,
            NoComposition bit NOT NULL, SourceAliases nvarchar(4000) COLLATE DATABASE_DEFAULT NULL, LegacyTypeId bigint NULL, LegacyCompositionId bigint NULL, IsDeleted bit NOT NULL);
        INSERT INTO #v
        SELECT e.Id, e.Code, MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseStream}}', v.ValueRefEntryId, NULL)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseName}}', v.ValueString, NULL)), e.ValidFrom, e.ValidTo,
               MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseTemperature}}', v.ValueNumeric, NULL)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseDensityOp}}', v.ValueNumeric, NULL)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseMwHysys}}', v.ValueNumeric, NULL)),
               MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseZ}}', v.ValueNumeric, NULL)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseRuleParse}}', v.ValueString, NULL)),
               MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseNoComposition}}' AND v.ValueBool = 1, 1, 0)), MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseFlertAliases}}', v.ValueString, NULL)),
               CAST(MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseLegacyTypeId}}', v.ValueNumeric, NULL)) AS bigint), CAST(MAX(IIF(f.Code = N'{{FlertCompositionSchema.CaseLegacyCompositionId}}', v.ValueNumeric, NULL)) AS bigint),
               IIF(e.IsDeleted = 1 OR e.IsActive = 0, 1, 0)
          FROM dic.RegistryEntry AS e
          LEFT JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id
          LEFT JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
         WHERE e.RegistryDefId = @cases AND NOT EXISTS (SELECT 1 FROM gas.CompositionVersion AS t WHERE t.Id = e.Id)
         GROUP BY e.Id, e.Code, e.ValidFrom, e.ValidTo, e.IsDeleted, e.IsActive;

        -- A deleted record that was never complete has nothing to keep.
        DELETE FROM #s WHERE IsDeleted = 1 AND NULLIF(LTRIM(Name), N'') IS NULL;
        DELETE FROM #v WHERE IsDeleted = 1 AND (StreamEntryId IS NULL OR NULLIF(LTRIM(Name), N'') IS NULL);

        CREATE TABLE #c (VersionEntryId int NOT NULL, ComponentEntryId int NULL, MolPct decimal(34,16) NULL, EntryId int NOT NULL);
        INSERT INTO #c
        SELECT p.VersionEntryId, p.ComponentEntryId, p.MolPct, p.EntryId
          FROM (SELECT e.Id AS EntryId, MAX(IIF(f.Code = N'{{FlertCompositionSchema.RowCase}}', v.ValueRefEntryId, NULL)) AS VersionEntryId,
                       MAX(IIF(f.Code = N'{{FlertCompositionSchema.RowComponent}}', v.ValueRefEntryId, NULL)) AS ComponentEntryId, MAX(IIF(f.Code = N'{{FlertCompositionSchema.RowMolPct}}', v.ValueNumeric, NULL)) AS MolPct
                  FROM dic.RegistryEntry AS e
                  JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id
                  JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
                 WHERE e.RegistryDefId = @rows AND e.IsDeleted = 0 AND e.IsActive = 1
                 GROUP BY e.Id) AS p
         WHERE p.VersionEntryId IN (SELECT EntryId FROM #v);

        SET @bad = LEFT(STUFF((
            SELECT CONCAT(N', ', b.Code) FROM (
                SELECT Code FROM #s WHERE NULLIF(LTRIM(Name), N'') IS NULL
                UNION SELECT Code FROM #s WHERE StreamId IN (SELECT StreamId FROM #s WHERE StreamId IS NOT NULL GROUP BY StreamId HAVING COUNT(*) > 1)
                UNION SELECT s.Code FROM #s AS s JOIN #s AS o ON o.Name = s.Name AND o.IsOnshore = s.IsOnshore AND o.EntryId <> s.EntryId WHERE s.IsDeleted = 0 AND o.IsDeleted = 0
                UNION SELECT v.Code FROM #v AS v WHERE NULLIF(LTRIM(v.Name), N'') IS NULL
                       OR NOT EXISTS (SELECT 1 FROM dic.RegistryEntry AS e WHERE e.Id = v.StreamEntryId AND e.RegistryDefId = @streams)
                UNION SELECT v.Code FROM #v AS v JOIN #v AS o ON o.StreamEntryId = v.StreamEntryId AND o.Name = v.Name AND o.EntryId <> v.EntryId
                       AND ISNULL(o.ValidFrom, '00010101') = ISNULL(v.ValidFrom, '00010101') WHERE v.IsDeleted = 0 AND o.IsDeleted = 0
                UNION SELECT v.Code FROM #v AS v JOIN #c AS c ON c.VersionEntryId = v.EntryId WHERE c.ComponentEntryId IS NULL
                UNION SELECT v.Code FROM #v AS v JOIN (SELECT VersionEntryId FROM #c GROUP BY VersionEntryId, ComponentEntryId HAVING COUNT(*) > 1) AS d ON d.VersionEntryId = v.EntryId
            ) AS b ORDER BY b.Code FOR XML PATH('')), 1, 2, N''), 1800);
        IF @bad IS NOT NULL
        BEGIN
            SET @bad = CONCAT(N'GAS02: these records of the gas composition are incomplete or doubled and would be lost. Correct them on the page "Gas composition" of the version in use, then update again: ', @bad);
            THROW 50440, @bad, 1;
        END;

        SET IDENTITY_INSERT gas.Stream ON;
        INSERT INTO gas.Stream (Id, StreamId, Code, Number, Name, IsOnshore, IsSour, IsHmb, HmbDoc, StreamGroup, IsHidden, IsDeleted)
        SELECT s.EntryId, ISNULL(s.StreamId, m.Top1 + ROW_NUMBER() OVER (PARTITION BY IIF(s.StreamId IS NULL, 1, 0) ORDER BY s.EntryId)),
               s.Code, s.Number, s.Name, s.IsOnshore, s.IsSour, s.IsHmb, s.HmbDoc, s.StreamGroup, s.IsHidden, s.IsDeleted
          FROM #s AS s
         CROSS JOIN (SELECT ISNULL(MAX(x.Id), 0) AS Top1 FROM (SELECT StreamId AS Id FROM #s UNION ALL SELECT StreamId FROM gas.Stream) AS x) AS m;
        SET IDENTITY_INSERT gas.Stream OFF;

        INSERT INTO gas.[Case] (StreamId, Name, IsDeleted)
        SELECT t.Id, v.Name, MIN(CAST(v.IsDeleted AS int))
          FROM #v AS v JOIN gas.Stream AS t ON t.Id = v.StreamEntryId
         WHERE NOT EXISTS (SELECT 1 FROM gas.[Case] AS c WHERE c.StreamId = t.Id AND c.Name = v.Name)
         GROUP BY t.Id, v.Name;

        SET IDENTITY_INSERT gas.CompositionVersion ON;
        INSERT INTO gas.CompositionVersion (Id, CaseId, Code, ValidFrom, ValidTo, TemperatureC, DensityOp, MwHysys, Z, RuleParse, NoComposition, SourceAliases, LegacyTypeId,
               LegacyCompositionId, Revision, IsDeleted)
        SELECT v.EntryId, c.Id, v.Code, v.ValidFrom, v.ValidTo, v.TemperatureC, v.DensityOp, v.MwHysys, v.Z, v.RuleParse, v.NoComposition, v.SourceAliases, v.LegacyTypeId,
               v.LegacyCompositionId, 1, v.IsDeleted
          FROM #v AS v
          JOIN gas.Stream AS t ON t.Id = v.StreamEntryId
          JOIN gas.[Case] AS c ON c.StreamId = t.Id AND c.Name = v.Name;
        SET IDENTITY_INSERT gas.CompositionVersion OFF;

        INSERT INTO gas.CompositionValue (VersionId, ComponentEntryId, MolPct)
        SELECT c.VersionEntryId, c.ComponentEntryId, c.MolPct FROM #c AS c;

        DECLARE @next nvarchar(200) = (SELECT CONCAT(N'ALTER SEQUENCE gas.StreamIdSeq RESTART WITH ', MAX(StreamId) + 1) FROM gas.Stream HAVING COUNT(*) > 0);
        IF EXISTS (SELECT 1 FROM #s) EXEC (@next);

        DROP TABLE #s, #v, #c;
        """;
}
