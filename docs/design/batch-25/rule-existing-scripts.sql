-- F400 portion 1: methodology versions whose results can change. READ ONLY, syntax of SQL Server 2016. Explanation: rule-existing-scripts.md.
-- Part 1: one row a version. Part 2: the hidden owners that really make a difference on @LastDay. Run both with the same @LastDay.
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
DECLARE @LastDay date = NULL;                       -- last day of the month asked about; NULL - today
SET @LastDay = COALESCE(@LastDay, CAST(SYSUTCDATETIME() AS date));
DECLARE @FirstDay date = DATEADD(day, 1 - DAY(@LastDay), @LastDay);

-- ---------------------------------------------------------------------------------------------------------------- part 1
WITH ver AS (                                       -- what a calculation can take: published (1) or deprecated (2), with a date
    SELECT v.Id, v.MethodologyId, v.Version, v.EffectiveFrom, v.Status, v.Engine, v.NumericMode, v.ScriptText
      FROM calc.MethodologyVersion AS v
     WHERE v.Status IN (1, 2) AND v.EffectiveFrom IS NOT NULL
), txt AS (                                         -- every text of a version that is calculated
    SELECT ver.Id AS VersionId, N'script' AS Place, ver.ScriptText AS Body FROM ver WHERE ver.ScriptText IS NOT NULL AND ver.Engine = 1
    UNION ALL
    SELECT f.MethodologyVersionId, CONCAT(N'formula ', f.Code), CAST(f.Expression AS nvarchar(max))
      FROM calc.MethodologyFormula AS f JOIN ver ON ver.Id = f.MethodologyVersionId AND ver.Engine = 0
    UNION ALL
    SELECT c.MethodologyVersionId, N'category rule', CAST(c.Expression AS nvarchar(max))
      FROM calc.CategoryRule AS c JOIN ver ON ver.Id = c.MethodologyVersionId AND ver.Engine = 0
), hit AS (
    SELECT t.VersionId, t.Place, k.Name, k.Class
      FROM txt AS t
     CROSS JOIN (VALUES (N'REGSUM', 'A'), (N'REGCOUNT', 'C'), (N'REGAVG', 'B'), (N'REGMIN', 'B'), (N'REGMAX', 'B'),
                        (N'Sum(', 'T'), (N'Sum (', 'T'), (N'Count(', 'T'), (N'Count (', 'T'), (N'Any(', 'T'), (N'Any (', 'T')) AS k (Name, Class)
     WHERE CHARINDEX(k.Name COLLATE Latin1_General_BIN2, t.Body COLLATE Latin1_General_BIN2) > 0
       AND (k.Class <> 'T' OR (t.Place = N'script' AND CHARINDEX(N'table ' COLLATE Latin1_General_BIN2, t.Body COLLATE Latin1_General_BIN2) > 0))
), edge AS (                                        -- a methodology imports a methodology, by any of its versions
    SELECT DISTINCT ver.MethodologyId AS FromId, i.ImportedMethodologyId AS ToId
      FROM calc.MethodologyImport AS i JOIN ver ON ver.Id = i.MethodologyVersionId
), lib AS (                                         -- version -> library, also a library of a library
    SELECT ver.Id AS VersionId, i.ImportedMethodologyId AS LibraryId, 1 AS Lvl
      FROM calc.MethodologyImport AS i JOIN ver ON ver.Id = i.MethodologyVersionId
    UNION ALL
    SELECT lib.VersionId, edge.ToId, lib.Lvl + 1 FROM lib JOIN edge ON edge.FromId = lib.LibraryId WHERE lib.Lvl < 8
), found AS (
    SELECT hit.VersionId, hit.Name, hit.Class, hit.Place FROM hit
    UNION
    SELECT l.VersionId, h.Name, h.Class, CONCAT(N'library ', m.Code)
      FROM (SELECT DISTINCT VersionId, LibraryId FROM lib) AS l
      JOIN ver AS lv ON lv.MethodologyId = l.LibraryId
      JOIN hit AS h ON h.VersionId = lv.Id
      JOIN calc.Methodology AS m ON m.Id = l.LibraryId
)
SELECT m.Code AS Methodology, v.Version, v.EffectiveFrom,
       (SELECT MIN(n.EffectiveFrom) FROM ver AS n WHERE n.MethodologyId = v.MethodologyId AND n.EffectiveFrom > v.EffectiveFrom) AS ReplacedFrom,
       CASE v.Engine WHEN 1 THEN 'script' ELSE 'formulas' END AS Engine, CASE v.NumericMode WHEN 0 THEN 'Legacy' ELSE 'Strict' END AS Mode,
       MAX(CASE WHEN f.Class = 'A' THEN 1 ELSE 0 END) AS ZeroCanBecomeReason,   -- REGSUM (portion 1)
       MAX(CASE WHEN f.Class = 'C' THEN 1 ELSE 0 END) AS CountGetsNote,         -- REGCOUNT: a note, the number stays
       MAX(CASE WHEN f.Class = 'B' THEN 1 ELSE 0 END) AS BlankCanGetReason,     -- REGAVG, REGMIN, REGMAX (portion 1, no number changes)
       MAX(CASE WHEN f.Class = 'T' THEN 1 ELSE 0 END) AS TableZero,             -- Sum over a table (portion 2, not 1); Count/Any only a note
       STUFF((SELECT DISTINCT N', ' + x.Name + N' in ' + x.Place FROM found AS x WHERE x.VersionId = v.Id
                 FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS WhereFound,
       STUFF((SELECT DISTINCT N', ' + d.Code FROM cfg.RegistryUse AS u JOIN cfg.RegistryDef AS d ON d.Id = u.RegistryDefId
               WHERE u.SourceKind = 1 AND u.SourceId = v.Id
                 FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, N'') AS RegistriesRead,
       (SELECT COUNT(*) FROM cfg.CalculationBinding AS b WHERE b.MethodologyId = v.MethodologyId AND b.IsActive = 1) AS ColumnsFilled,
       (SELECT COUNT(*) FROM calc.CalcSubject AS s WHERE s.MethodologyId = v.MethodologyId AND s.IsActive = 1 AND s.DeletedAt IS NULL) AS PiCalculations
  FROM found AS f
  JOIN ver AS v ON v.Id = f.VersionId
  JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
 GROUP BY m.Code, v.Id, v.MethodologyId, v.Version, v.EffectiveFrom, v.Engine, v.NumericMode
 ORDER BY ZeroCanBecomeReason DESC, m.Code, v.EffectiveFrom;

-- ---------------------------------------------------------------------------------------------------------------- part 2
-- For every version with REGSUM in its OWN text: entries that own rows of the registries it reads (the row is PART OF the
-- entry: RelationKind 1), and that are in force on no day of the month of @LastDay. A plain link to a hidden entry gives #REF today, not 0.
SELECT m.Code AS Methodology, v.Version, child.Code AS RegistrySummed, fd.Code AS PointsBy, owner.Code AS HiddenIn,
       COUNT(DISTINCT CASE WHEN e.IsActive = 0 THEN e.Id END) AS DraftOrOff,
       COUNT(DISTINCT CASE WHEN e.IsActive = 1 AND e.ValidTo IS NOT NULL AND e.ValidTo <= @FirstDay THEN e.Id END) AS Ended,
       COUNT(DISTINCT CASE WHEN e.IsActive = 1 AND e.ValidFrom IS NOT NULL AND e.ValidFrom > @LastDay THEN e.Id END) AS NotYet,
       COUNT(DISTINCT rv.RegistryEntryId) AS RowsOfThem
  FROM calc.MethodologyVersion AS v
  JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
  JOIN (SELECT DISTINCT SourceId, RegistryDefId FROM cfg.RegistryUse WHERE SourceKind = 1) AS u ON u.SourceId = v.Id
  JOIN cfg.RegistryDef AS child ON child.Id = u.RegistryDefId
  JOIN cfg.RegistryFieldDef AS fd ON fd.RegistryDefId = child.Id AND fd.DataType = 5 AND fd.RelationKind = 1
  JOIN cfg.RegistryDef AS owner ON owner.Id = fd.RefRegistryDefId
  JOIN dic.RegistryEntry AS e ON e.RegistryDefId = owner.Id AND e.IsDeleted = 0
       AND (e.IsActive = 0 OR e.ValidTo <= @FirstDay OR e.ValidFrom > @LastDay)
  JOIN dic.RegistryValue AS rv ON rv.ValueRefEntryId = e.Id AND rv.RegistryFieldDefId = fd.Id
 WHERE v.Status IN (1, 2) AND v.EffectiveFrom <= @LastDay
   AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion AS n WHERE n.MethodologyId = v.MethodologyId AND n.Status IN (1, 2)
                      AND n.EffectiveFrom <= @LastDay AND n.EffectiveFrom > v.EffectiveFrom)
   AND (CHARINDEX(N'REGSUM', v.ScriptText) > 0
        OR EXISTS (SELECT 1 FROM calc.MethodologyFormula AS f WHERE f.MethodologyVersionId = v.Id
                      AND CHARINDEX(N'REGSUM', f.Expression) > 0))
 GROUP BY m.Code, v.Version, child.Code, fd.Code, owner.Code
 ORDER BY m.Code, child.Code, fd.Code
OPTION (RECOMPILE);
