// src/Ecr.Infrastructure/Persistence/SourceBindingDropSql.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ direct-ref-cleanup P4 (AC-3/AC-21): кроки міграції, що знімає <c>cfg.DocumentSourceBinding</c>. Окремими константами, щоб
/// тест виконав рівно той самий текст (<c>SourceBindingDropMigrationTests</c>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ <see cref="Preflight"/> відмовляє (fail-closed), доки довідник, який наповнювала зв'язка (і завжди
/// <c>LAND_HSE400_COMPOSITION</c>), ще читає ЖИВА версія — <see cref="LiveTemplateVersions"/>,
/// <see cref="LiveMethodologyVersions"/>; те саме визначення бере остаточне видалення довідника
/// (<see cref="RegistryDeletionStore"/>). Чернетки, замінені й виведені версії без проєктів не заважають: їх лише показують.
/// </para>
/// <para>Апострофів у текстах <see cref="CopySettings"/> і <see cref="RewriteRunStates"/> немає — їх виконує <c>EXEC</c>.</para>
/// </remarks>
public static class SourceBindingDropSql
{
    /// <summary>Номер помилки відмови.</summary>
    public const int RefusalNumber = 50584;

    /// <summary>
    /// ЖИВІ версії шаблонів (одне визначення для міграції й остаточного видалення довідника): опублікована або будь-яка, крім
    /// чернетки, на якій стоїть незаархівований проєкт (зокрема минулі періоди — <c>doc.ProjectTemplateVersion</c>).
    /// </summary>
    public const string LiveTemplateVersions = """
        SELECT lv.Id
          FROM cfg.TemplateVersion AS lv
         WHERE lv.Status = 1
            OR (lv.Status = 2
                AND (EXISTS (SELECT 1 FROM doc.Project AS p WHERE p.TemplateVersionId = lv.Id AND p.Status <> 4)
                     OR EXISTS (SELECT 1 FROM doc.ProjectTemplate AS pt JOIN doc.Project AS p ON p.Id = pt.ProjectId
                                 WHERE pt.CurrentTemplateVersionId = lv.Id AND p.Status <> 4)
                     OR EXISTS (SELECT 1 FROM doc.ProjectTemplateVersion AS pv JOIN doc.Project AS p ON p.Id = pv.ProjectId
                                 WHERE pv.TemplateVersionId = lv.Id AND p.Status <> 4)))
        """;

    /// <summary>
    /// Версії, серед яких вибирає продукт (<c>MethodologyVersionKey.Currency</c>: пізніша дата → старший номер
    /// <c>System.Version</c> → більший Id). Номер, який не розбирається (2–4 числові частини), — <c>NULL</c>: таку версію
    /// за рівної дати ніхто «не б'є» (fail-closed).
    /// </summary>
    private const string SelectableVersions = """
        SELECT x.Id, x.MethodologyId, x.Status, x.EffectiveFrom,
               CASE WHEN q.Dots BETWEEN 1 AND 3 AND x.Version COLLATE Latin1_General_BIN2 NOT LIKE N'%[^0-9.]%'
                    THEN RIGHT(CONCAT('0000000000', TRY_CAST(PARSENAME(x.Version, q.Dots + 1) AS int)), 10)
                         + RIGHT(CONCAT('0000000000', TRY_CAST(PARSENAME(x.Version, q.Dots) AS int)), 10)
                         + CASE WHEN q.Dots >= 2 THEN RIGHT(CONCAT('0000000000', TRY_CAST(PARSENAME(x.Version, q.Dots - 1) AS int)), 10) ELSE '' END
                         + CASE WHEN q.Dots >= 3 THEN RIGHT(CONCAT('0000000000', TRY_CAST(PARSENAME(x.Version, q.Dots - 2) AS int)), 10) ELSE '' END
                         + CASE WHEN TRY_CAST(PARSENAME(x.Version, q.Dots + 1) AS int) IS NULL OR TRY_CAST(PARSENAME(x.Version, q.Dots) AS int) IS NULL
                                  OR (q.Dots >= 2 AND TRY_CAST(PARSENAME(x.Version, q.Dots - 1) AS int) IS NULL)
                                  OR (q.Dots >= 3 AND TRY_CAST(PARSENAME(x.Version, q.Dots - 2) AS int) IS NULL)
                                THEN NULL ELSE '' END
               END COLLATE Latin1_General_BIN2 AS SortKey
          FROM calc.MethodologyVersion AS x
         CROSS APPLY (SELECT LEN(x.Version) - LEN(REPLACE(x.Version, N'.', N'')) AS Dots) AS q
         WHERE x.EffectiveFrom IS NOT NULL AND x.Status IN (1, 2)
        """;

    private const string BetterVersion =
        "n.MethodologyId = s.MethodologyId AND n.EffectiveFrom <= d.OnDate AND (n.EffectiveFrom > s.EffectiveFrom"
        + " OR (n.EffectiveFrom = s.EffectiveFrom AND (n.SortKey > s.SortKey OR (n.SortKey = s.SortKey AND n.Id > s.Id))))";

    /// <summary>
    /// ЖИВІ версії методологій: ті, що вибір за датою ДАЄ хоч одному періоду незаархівованого проєкту (дата — кінець періоду)
    /// або дав би майбутньому періоду (найновіша чинна). Обидва правила продукту: прогін і сценарії
    /// (<c>MethodologyResolver</c> — лише опубліковані) та бібліотеки й <c>Methodology.VersionOn</c> (і виведені).
    /// </summary>
    /// <remarks>
    /// Замінена й ніколи не вибрана версія (стоїть <c>Published</c>, бо вивести версію методології нічим) — не жива. Прив'язка
    /// шаблону проєкту до методології НЕ перевіряється: імпорти й читання результатів доходять і до неприв'язаних (строгіше).
    /// </remarks>
    public static readonly string LiveMethodologyVersions = $"""
        SELECT s.Id
          FROM ({SelectableVersions}) AS s
         WHERE EXISTS (SELECT 1
                         FROM (SELECT per.PeriodEnd AS OnDate FROM doc.Period AS per JOIN doc.Project AS p ON p.Id = per.ProjectId
                                WHERE p.Status <> 4
                               UNION SELECT CAST('99991231' AS date)) AS d
                        WHERE s.EffectiveFrom <= d.OnDate
                          AND (NOT EXISTS (SELECT 1 FROM ({SelectableVersions}) AS n WHERE {BetterVersion})
                               OR (s.Status = 1
                                   AND NOT EXISTS (SELECT 1 FROM ({SelectableVersions}) AS n WHERE n.Status = 1 AND {BetterVersion}))))
        """;

    /// <summary>
    /// Посилання на довідники <c>#P4Codes(Code)</c> версіями шаблонів і методологій: вид, місце, чи блокує (жива версія).
    /// </summary>
    public static readonly string References = $"""
        SELECT N'template version' AS Kind,
               CONCAT(t.Code, N' ', v.Version, CASE v.Status WHEN 0 THEN N' (draft)' WHEN 2 THEN N' (deprecated)' ELSE N'' END,
                      N' ', COUNT(*), N' formula(s)') AS Location,
               CAST(CASE WHEN v.Id IN ({LiveTemplateVersions}) THEN 1 ELSE 0 END AS bit) AS Blocking
          FROM cfg.FormulaDef AS f
          JOIN cfg.TableDef AS td ON td.Id = f.TableDefId
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = sd.TemplateVersionId
          JOIN cfg.Template AS t ON t.Id = v.TemplateId
         WHERE f.IsDeleted = 0
           AND EXISTS (SELECT 1 FROM #P4Codes AS c
                        WHERE CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, f.Expression COLLATE Latin1_General_100_CI_AS) > 0)
         GROUP BY t.Code, v.Id, v.Version, v.Status
        UNION ALL
        SELECT N'methodology version',
               CONCAT(m.Code, N' v', v.Version, CASE v.Status WHEN 0 THEN N' (draft)' WHEN 2 THEN N' (deprecated)' ELSE N'' END),
               CAST(CASE WHEN v.Id IN ({LiveMethodologyVersions}) THEN 1 ELSE 0 END AS bit)
          FROM calc.MethodologyVersion AS v
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE EXISTS (SELECT 1 FROM #P4Codes AS c
                        WHERE (v.Engine = 1
                               AND CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, v.ScriptText COLLATE Latin1_General_100_CI_AS) > 0)
                           OR (v.Engine = 0
                               AND EXISTS (SELECT 1 FROM calc.MethodologyFormula AS f
                                            WHERE f.MethodologyVersionId = v.Id
                                              AND CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, f.Expression COLLATE Latin1_General_100_CI_AS) > 0)))
        """;

    /// <summary>
    /// Перевірка перед зняттям: живі посилання → <c>THROW</c> з переліком, нічого не змінено. Неживі (чернетки, замінені й
    /// виведені версії) — лише рядок <c>PRINT</c>.
    /// </summary>
    public static readonly string Preflight = """
        IF OBJECT_ID(N'cfg.DocumentSourceBinding', N'U') IS NOT NULL
        BEGIN
            CREATE TABLE #P4Codes (Code nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL);
            INSERT INTO #P4Codes (Code)
            SELECT N'LAND_HSE400_COMPOSITION'
            UNION
            SELECT r.Code FROM cfg.DocumentSourceBinding AS b JOIN cfg.RegistryDef AS r ON r.Id = b.RegistryDefId;

            CREATE TABLE #P4Refs (Kind nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL, Location nvarchar(400) COLLATE DATABASE_DEFAULT NOT NULL, Blocking bit NOT NULL);
            INSERT INTO #P4Refs (Kind, Location, Blocking)
        """ + "\n" + References + ";\n" + """
            DECLARE @p4Count int = (SELECT COUNT(*) FROM #P4Refs WHERE Blocking = 1);
            DECLARE @p4Skipped int = (SELECT COUNT(*) FROM #P4Refs WHERE Blocking = 0);
            DECLARE @p4List nvarchar(1200) = STUFF((SELECT TOP (8) N'; ' + x.Kind + N' ' + x.Location FROM #P4Refs AS x
                                                     WHERE x.Blocking = 1 ORDER BY x.Kind, x.Location FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(1200)'), 1, 2, N'');
            DROP TABLE #P4Refs;
            DROP TABLE #P4Codes;
            IF @p4Count > 0
            BEGIN
                DECLARE @p4Message nvarchar(2000) = CONCAT(
                    N'P4 refused: cfg.DocumentSourceBinding is not removed, ', @p4Count,
                    N' live reference(s) to the composition registry remain (convert to DOCVALUE, migrate the projects and deprecate the old versions first): ', @p4List);
                THROW 50584, @p4Message, 1;
            END
            IF @p4Skipped > 0
                PRINT CONCAT(N'P4: ', @p4Skipped, N' non-blocking reference(s) remain in draft, superseded or deprecated versions.');
        END
        """;

    /// <summary>Налаштування зв'язки і момент зміни стану → <c>cfg.Template</c> (повторний прогін P2 на останніх значеннях).</summary>
    public const string CopySettings = SourceSettingsMigrationSql.CopyBindingSettings + "\n" + """
        UPDATE t
           SET t.SourceStateChangedAt = b.UpdatedAt
          FROM cfg.Template AS t
          JOIN cfg.DocumentSourceBinding AS b
            ON b.SourceTemplateId = t.Id
           AND b.Id = (SELECT MIN(f.Id) FROM cfg.DocumentSourceBinding AS f WHERE f.SourceTemplateId = t.Id)
         WHERE t.SourceStateChangedAt IS NULL AND b.UpdatedAt IS NOT NULL;
        """;

    /// <summary>
    /// Стани джерела, записані прогонами під id зв'язки (<c>{id}:{документ}:{період}</c>), → ключ шаблону <c>t{шаблон}:…</c>.
    /// Без цього кожен затверджений період споживача показав би хибне «джерело змінено після затвердження».
    /// </summary>
    public const string RewriteRunStates = """
        UPDATE r
           SET r.SourceStateJson = j.Json
          FROM calc.CalculationRun AS r
         CROSS APPLY (SELECT CASE WHEN ISJSON(r.SourceStateJson) = 1 THEN r.SourceStateJson ELSE N'{}' END AS Doc) AS d
         CROSS APPLY (SELECT N'{' + STUFF((
                        SELECT N',"' + CASE WHEN b.Id IS NULL THEN k.[key] COLLATE DATABASE_DEFAULT
                                            ELSE CONCAT(N't', b.SourceTemplateId, SUBSTRING(k.[key], CHARINDEX(N':', k.[key]), 4000)) END
                               + N'":"' + k.[value] COLLATE DATABASE_DEFAULT + N'"'
                          FROM OPENJSON(d.Doc) AS k
                          LEFT JOIN cfg.DocumentSourceBinding AS b
                            ON CHARINDEX(N':', k.[key]) > 1
                           AND CAST(b.Id AS nvarchar(20)) = LEFT(k.[key], CHARINDEX(N':', k.[key]) - 1) COLLATE DATABASE_DEFAULT
                           FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N'}' AS Json) AS j
         WHERE r.SourceStateJson IS NOT NULL
           AND EXISTS (SELECT 1 FROM OPENJSON(d.Doc) AS k
                        JOIN cfg.DocumentSourceBinding AS b
                          ON k.[key] COLLATE DATABASE_DEFAULT LIKE CAST(b.Id AS nvarchar(20)) + N':%');
        """;

    /// <summary>Рядки зв'язки — в журнал безпеки (джерело для <c>Down</c>).</summary>
    public const string RetiredEventType = "DocumentSourceBindingRetired";

    /// <summary>Архівація рядків зв'язки перед <c>DROP</c>.</summary>
    public const string ArchiveRows = """
        IF EXISTS (SELECT 1 FROM cfg.DocumentSourceBinding)
            INSERT INTO aud.SecurityEvent (ChangedAt, EventType, TargetUserId, TargetRoleId, DetailsJson, ChangedByUserId, CorrelationId)
            SELECT SYSUTCDATETIME(), N'DocumentSourceBindingRetired', NULL, NULL,
                   (SELECT N'cfg.DocumentSourceBinding' AS [table],
                           (SELECT b.Id, b.Code, b.SourceTemplateId, t.Code AS TemplateCode, b.RegistryDefId, r.Code AS RegistryCode,
                                   b.MappingKind, b.SourceTableCodes, b.Policy, b.SourceState, b.ReadFromDocument,
                                   b.RecalculateDependents, b.UpdatedAt, b.UpdatedByUserId
                              FROM cfg.DocumentSourceBinding AS b
                              LEFT JOIN cfg.Template AS t ON t.Id = b.SourceTemplateId
                              LEFT JOIN cfg.RegistryDef AS r ON r.Id = b.RegistryDefId
                             ORDER BY b.Id FOR JSON PATH) AS bindings
                       FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                   0, N'P4DropDocumentSourceBinding';
        """;
}
