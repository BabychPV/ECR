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
public static partial class SourceBindingDropSql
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
    /// Формули шаблонів, які продукт ОБЧИСЛЮЄ (одне визначення для міграції й остаточного видалення довідника): не видалені,
    /// у живій версії. Видалена (<c>IsDeleted = 1</c>) формула нежива: повернути її нічим, клон версії лишає її видаленою.
    /// </summary>
    public const string LiveTemplateFormulas = $"""
        SELECT lf.Id
          FROM cfg.FormulaDef AS lf
          JOIN cfg.TableDef AS lt ON lt.Id = lf.TableDefId
          JOIN cfg.SheetDef AS ls ON ls.Id = lt.SheetDefId
         WHERE lf.IsDeleted = 0 AND ls.TemplateVersionId IN ({LiveTemplateVersions})
        """;

    /// <summary>
    /// Версії методологій, чиї РЯДКИ ФОРМУЛ продукт обчислює. Рядки версії-скрипта — лишок перенесення: рахує скрипт
    /// (<c>GenericCalculationModule.CanHandle</c>), а повернення рушія на формули перевіряє довідники
    /// (<c>expr.registryUnknown</c>). Виняток (fail-closed): формули бібліотеки чи імпортованої методології читає імпортер на
    /// формулах незалежно від рушія бібліотеки (<c>MethodologyStore.GetLibraryContentsAsync</c>).
    /// </summary>
    public const string ExecutableFormulaVersions = """
        SELECT ev.Id
          FROM calc.MethodologyVersion AS ev
          JOIN calc.Methodology AS em ON em.Id = ev.MethodologyId
         WHERE ev.Engine <> 1 OR em.Kind = 2
            OR EXISTS (SELECT 1 FROM calc.MethodologyImport AS ei WHERE ei.ImportedMethodologyId = em.Id)
        """;

    /// <summary>Живі версії методологій (<see cref="LiveMethodologyVersions"/>) з обчислюваними рядками формул.</summary>
    public static readonly string LiveFormulaVersions =
        $"SELECT fv.Id FROM ({ExecutableFormulaVersions}) AS fv WHERE fv.Id IN ({LiveMethodologyVersions})";

    /// <summary>
    /// Посилання на довідники <c>#P4Codes(Code)</c> версіями шаблонів і методологій: вид, місце, чи блокує (жива версія).
    /// </summary>
    public static readonly string References = $"""
        SELECT N'template version' AS Kind,
               CONCAT(t.Code, N' ', v.Version, CASE v.Status WHEN 0 THEN N' (draft)' WHEN 2 THEN N' (deprecated)' ELSE N'' END,
                      N' ', COUNT(*), N' formula(s)') AS Location,
               b.Blocking
          FROM cfg.FormulaDef AS f
          JOIN cfg.TableDef AS td ON td.Id = f.TableDefId
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = sd.TemplateVersionId
          JOIN cfg.Template AS t ON t.Id = v.TemplateId
         CROSS APPLY (SELECT CAST(CASE WHEN f.Id IN ({LiveTemplateFormulas}) THEN 1 ELSE 0 END AS bit) AS Blocking) AS b
         WHERE EXISTS (SELECT 1 FROM #P4Codes AS c
                        WHERE CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, f.Expression COLLATE Latin1_General_100_CI_AS) > 0)
         GROUP BY t.Code, v.Id, v.Version, v.Status, b.Blocking
        UNION ALL
        SELECT N'methodology version',
               CONCAT(m.Code, N' v', v.Version, CASE v.Status WHEN 0 THEN N' (draft)' WHEN 2 THEN N' (deprecated)' ELSE N'' END),
               CAST(CASE WHEN v.Id IN ({LiveMethodologyVersions}) THEN 1 ELSE 0 END AS bit)
          FROM calc.MethodologyVersion AS v
          JOIN calc.Methodology AS m ON m.Id = v.MethodologyId
         WHERE EXISTS (SELECT 1 FROM #P4Codes AS c
                        WHERE (v.Engine = 1
                               AND CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, v.ScriptText COLLATE Latin1_General_100_CI_AS) > 0)
                           OR (v.Id IN ({ExecutableFormulaVersions})
                               AND EXISTS (SELECT 1 FROM calc.MethodologyFormula AS f
                                            WHERE f.MethodologyVersionId = v.Id
                                              AND CHARINDEX(c.Code COLLATE Latin1_General_100_CI_AS, f.Expression COLLATE Latin1_General_100_CI_AS) > 0)))
        """;
}
