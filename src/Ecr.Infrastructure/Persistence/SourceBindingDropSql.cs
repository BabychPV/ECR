// src/Ecr.Infrastructure/Persistence/SourceBindingDropSql.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ direct-ref-cleanup P4 (AC-3/AC-21): кроки міграції, що знімає <c>cfg.DocumentSourceBinding</c>. Окремими константами, щоб
/// тест виконав рівно той самий текст (<c>SourceBindingDropMigrationTests</c>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ <see cref="Preflight"/> відмовляє (fail-closed), доки довідник, який наповнювала зв'язка (і завжди
/// <c>LAND_HSE400_COMPOSITION</c>), ще читає щось ЖИВЕ: опублікована версія шаблону; версія будь-якого стану, крім чернетки,
/// на якій стоїть незаархівований проєкт; опублікована версія методології; виведена версія методології, яку вибір за датою
/// (<c>Methodology.VersionOn</c>) ще дав би періоду незаархівованого проєкту. Чернетки й виведені версії без проєктів —
/// не заважають: їх лише показують.
/// </para>
/// <para>Апострофів у текстах <see cref="CopySettings"/> і <see cref="RewriteRunStates"/> немає — їх виконує <c>EXEC</c>.</para>
/// </remarks>
public static class SourceBindingDropSql
{
    /// <summary>Номер помилки відмови.</summary>
    public const int RefusalNumber = 50584;

    /// <summary>Живі посилання на довідники <c>@codes</c> (табличка <c>#P4Codes(Code)</c>): вид, місце.</summary>
    public const string LiveReferences = """
        SELECT N'template version' AS Kind, CONCAT(t.Code, N' v', v.Id, N' formula ', f.Id) AS Location
          FROM cfg.FormulaDef AS f
          JOIN cfg.TableDef AS d ON d.Id = f.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = d.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
          JOIN cfg.Template AS t ON t.Id = v.TemplateId
         WHERE f.IsDeleted = 0 AND v.Status <> 0
           AND EXISTS (SELECT 1 FROM #P4Codes AS c
                        WHERE CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, f.Expression COLLATE Latin1_General_100_CI_AS) > 0)
           AND (v.Status = 1
                OR EXISTS (SELECT 1 FROM doc.Project AS p WHERE p.TemplateVersionId = v.Id AND p.Status <> 4)
                OR EXISTS (SELECT 1 FROM doc.ProjectTemplate AS pt JOIN doc.Project AS p ON p.Id = pt.ProjectId
                            WHERE pt.CurrentTemplateVersionId = v.Id AND p.Status <> 4)
                OR EXISTS (SELECT 1 FROM doc.ProjectTemplateVersion AS pv JOIN doc.Project AS p ON p.Id = pv.ProjectId
                            WHERE pv.TemplateVersionId = v.Id AND p.Status <> 4))
        UNION ALL
        SELECT N'methodology version', CONCAT(m.Code, N' v', v.Version, CASE WHEN v.Status = 2 THEN N' (deprecated, still effective)' ELSE N'' END)
          FROM calc.MethodologyVersion AS v
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE v.Status IN (1, 2)
           AND EXISTS (SELECT 1 FROM #P4Codes AS c
                        WHERE CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, v.ScriptText COLLATE Latin1_General_100_CI_AS) > 0
                           OR (v.ScriptText IS NULL
                               AND EXISTS (SELECT 1 FROM calc.MethodologyFormula AS f
                                            WHERE f.MethodologyVersionId = v.Id
                                              AND CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, f.Expression COLLATE Latin1_General_100_CI_AS) > 0)))
           AND (v.Status = 1
                OR (v.EffectiveFrom IS NOT NULL
                    AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion AS n
                                     WHERE n.MethodologyId = v.MethodologyId AND n.Status IN (1, 2)
                                       AND n.EffectiveFrom = v.EffectiveFrom AND n.Version > v.Version)
                    AND EXISTS (SELECT 1 FROM doc.Period AS per JOIN doc.Project AS p ON p.Id = per.ProjectId
                                 WHERE p.Status <> 4 AND per.PeriodEnd >= v.EffectiveFrom
                                   AND NOT EXISTS (SELECT 1 FROM calc.MethodologyVersion AS n
                                                    WHERE n.MethodologyId = v.MethodologyId AND n.Status IN (1, 2)
                                                      AND n.EffectiveFrom > v.EffectiveFrom AND n.EffectiveFrom <= per.PeriodStart))))
        """;

    /// <summary>Перевірка перед зняттям: живі посилання → <c>THROW</c> з переліком, нічого не змінено.</summary>
    public const string Preflight = """
        IF OBJECT_ID(N'cfg.DocumentSourceBinding', N'U') IS NOT NULL
        BEGIN
            CREATE TABLE #P4Codes (Code nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL);
            INSERT INTO #P4Codes (Code)
            SELECT N'LAND_HSE400_COMPOSITION'
            UNION
            SELECT r.Code FROM cfg.DocumentSourceBinding AS b JOIN cfg.RegistryDef AS r ON r.Id = b.RegistryDefId;

            CREATE TABLE #P4Refs (Kind nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL, Location nvarchar(400) COLLATE DATABASE_DEFAULT NOT NULL);
            INSERT INTO #P4Refs (Kind, Location)
        """ + "\n" + LiveReferences + ";\n" + """
            DECLARE @p4Count int = (SELECT COUNT(*) FROM #P4Refs);
            DECLARE @p4List nvarchar(1200) = STUFF((SELECT TOP (8) N'; ' + x.Kind + N' ' + x.Location FROM #P4Refs AS x
                                                     ORDER BY x.Kind, x.Location FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(1200)'), 1, 2, N'');
            DROP TABLE #P4Refs;
            DROP TABLE #P4Codes;
            IF @p4Count > 0
            BEGIN
                DECLARE @p4Message nvarchar(2000) = CONCAT(
                    N'P4 refused: cfg.DocumentSourceBinding is not removed, ', @p4Count,
                    N' live reference(s) to the composition registry remain (convert to DOCVALUE, migrate the projects and deprecate the old versions first): ', @p4List);
                THROW 50584, @p4Message, 1;
            END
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
