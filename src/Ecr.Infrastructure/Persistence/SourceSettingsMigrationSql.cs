// src/Ecr.Infrastructure/Persistence/SourceSettingsMigrationSql.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P2 (AC-12, DESIGN §2b): крок ДАНИХ міграції P2 — налаштування зв'язки B80 (стан, політика, перерахунок
/// залежних) переносяться в <c>cfg.Template</c> шаблону-джерела. Окремою константою, щоб тест виконав рівно той самий текст,
/// що й міграція (<c>SourceSettingsMigrationSqlTests</c>).
/// </summary>
/// <remarks>
/// ⚠ Кілька зв'язок одного шаблону — значення першої за id (так само читає <see cref="SourceLinks"/>). Повторний прогін нічого
/// не змінює (ідемпотентний скрипт міграцій). Шаблон без зв'язки лишається з умовчаннями схеми (Any, запит із причиною,
/// перераховувати залежних).
/// </remarks>
public static class SourceSettingsMigrationSql
{
    /// <summary>Перенесення налаштувань зв'язки в шаблон-джерело.</summary>
    public const string CopyBindingSettings = """
        UPDATE t
           SET t.SourceState = b.SourceState,
               t.SourcePolicy = b.Policy,
               t.SourceRecalculateDependents = b.RecalculateDependents
          FROM cfg.Template AS t
          JOIN cfg.DocumentSourceBinding AS b
            ON b.SourceTemplateId = t.Id
           AND b.Id = (SELECT MIN(f.Id) FROM cfg.DocumentSourceBinding AS f WHERE f.SourceTemplateId = t.Id)
         WHERE t.SourceState <> b.SourceState
            OR t.SourcePolicy <> b.Policy
            OR t.SourceRecalculateDependents <> b.RecalculateDependents;
        """;
}
