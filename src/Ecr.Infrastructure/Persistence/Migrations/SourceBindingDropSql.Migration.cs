// src/Ecr.Infrastructure/Persistence/Migrations/SourceBindingDropSql.Migration.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>Текст міграції <c>P4DropDocumentSourceBinding</c> (її DDL — лише тут; застосунок DDL-прав не має, D-66).</summary>
public static partial class SourceBindingDropSql
{
    /// <summary>
    /// Перевірка перед зняттям (властивість: порядок ініціалізації полів у частинах класу не визначено): живі посилання → <c>THROW</c> з переліком, нічого не змінено. Неживі (чернетки, замінені й
    /// виведені версії) — лише рядок <c>PRINT</c>.
    /// </summary>
    public static string Preflight => """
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

    /// <summary>
    /// ✎ P4 рев'ю M3: пакет <c>DROP</c> сам повторює перевірку (<see cref="Preflight"/> перед <c>DROP TABLE</c> в одному пакеті):
    /// накочений без <c>sqlcmd -b</c> чи окремо, він на живій версії відмовляє (<c>THROW</c> обриває пакет), а не знімає таблицю.
    /// </summary>
    /// <remarks>
    /// Копія перевірки з іншими іменами тимчасових таблиць і змінних: у ідемпотентному скрипті обидва тексти — в одному пакеті, а
    /// повторне оголошення <c>#P4Codes</c>/<c>@p4Count</c> ламає компіляцію пакета (помилка 2714).
    /// </remarks>
    public static string DropGuarded
        => Preflight.Replace("#P4", "#P4D", StringComparison.Ordinal).Replace("@p4", "@p4d", StringComparison.Ordinal)
           + "\nDROP TABLE IF EXISTS cfg.DocumentSourceBinding;";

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
    /// Кілька зв'язок одного шаблону (✎ рев'ю M4) дають один ключ: лишається значення зв'язки з меншим id — тієї самої, чиї налаштування
    /// бере <see cref="CopySettings"/> (дублікат ключа в JSON читач мовчки віддав би останньому).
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
                         WHERE b.Id IS NULL
                            OR NOT EXISTS (SELECT 1
                                             FROM OPENJSON(d.Doc) AS k2
                                             JOIN cfg.DocumentSourceBinding AS b2
                                               ON CHARINDEX(N':', k2.[key]) > 1
                                              AND CAST(b2.Id AS nvarchar(20)) = LEFT(k2.[key], CHARINDEX(N':', k2.[key]) - 1) COLLATE DATABASE_DEFAULT
                                            WHERE b2.SourceTemplateId = b.SourceTemplateId AND b2.Id < b.Id
                                              AND SUBSTRING(k2.[key], CHARINDEX(N':', k2.[key]), 4000) = SUBSTRING(k.[key], CHARINDEX(N':', k.[key]), 4000))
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
