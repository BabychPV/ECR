using Ecr.Application.Common;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>Завдання фонового переносу проєкту документа на нову версію шаблону (D-2 RC15B).</summary>
/// <param name="DocumentId">Документ, з якого відкрили перенос (його проєкт переноситься весь).</param>
/// <param name="TargetVersionId">Цільова версія того самого шаблону.</param>
/// <param name="Mode">Режим (<see cref="VersionMigrationMode"/> рядком: payload не залежить від налаштувань конвертерів).</param>
/// <param name="Actor">
/// Хто поставив задачу — від його імені вона й виконується (права, гранти, підпис журналу), як
/// <see cref="ExcelImportTask"/> (F-01). <c>null</c> — завдання без автора: відмовляє <c>ECR-AUTH-0401</c>.
/// </param>
/// <param name="TableRenames">
/// Мапа «було → стало» кодів таблиць (і колонок) — із запиту; <c>null</c> — без мапи (задачі, поставлені до цього
/// поля, десеріалізуються з <c>null</c> і ведуть себе як раніше).
/// </param>
/// <param name="AcceptGuardedOverwrite">
/// ACC-OW: згода на перезапис похідних значень (нова комірочна формула на комірці зі значенням); задачі, поставлені
/// до цього поля, десеріалізуються з <c>false</c> і ведуть себе як раніше.
/// </param>
/// <param name="LookupRemaps">
/// Мапи записів Lookup по полях шапки (із запиту); <c>null</c> — без мап (задачі, поставлені до цього поля,
/// десеріалізуються з <c>null</c> і ведуть себе як раніше).
/// </param>
/// <param name="AllowLockedDocuments">
/// Згода мігрувати шапку документів із поданими/затвердженими аркушами (із запиту); задачі, поставлені до цього поля,
/// десеріалізуються з <c>false</c> і ведуть себе як раніше.
/// </param>
/// <param name="BackupConfirmation">
/// Підтвердження резервної копії (шлях і/або час) із запиту; обов'язкове від 
/// <c>MigrateDocumentVersionHandler.BackupConfirmationThreshold</c> значень, пишеться в журнал безпеки; 
/// задачі, поставлені до цього поля, десеріалізуються з <c>null</c>.
/// </param>
/// <param name="Range">
/// Обсяг переносу (<see cref="VersionMigrationRange"/> рядком); <c>null</c> — увесь проєкт (задачі, поставлені до
/// RPT-STABLE Part B).
/// </param>
/// <param name="FromPeriodKey">Запитаний період X для <c>FromMonth</c>; <c>null</c> — не задано.</param>
public sealed record MigrateDocumentVersionTask(
    long DocumentId, int TargetVersionId, string Mode, JobActor? Actor = null,
    IReadOnlyList<VersionMigrationTableRename>? TableRenames = null,
    bool AcceptGuardedOverwrite = false,
    IReadOnlyList<VersionMigrationLookupRemap>? LookupRemaps = null,
    bool AllowLockedDocuments = false,
    string? BackupConfirmation = null,
    string? Range = null,
    int? FromPeriodKey = null);

/// <summary>Підсумок фонового переносу.</summary>
/// <param name="ToVersion">Цільова версія.</param>
/// <param name="DocumentCount">Скільки документів проєкту.</param>
/// <param name="TransferredValues">Скільки значень перенесено (0, якщо вже було перенесено).</param>
/// <param name="AlreadyMigrated">Проєкт уже стояв на цільовій версії: задача нічого не змінила.</param>
/// <param name="MappingsRemapped">D-1: скільки мапінгів збору перенесено на колонки цільової версії.</param>
/// <param name="MappingsUnmapped">D-1: активних мапінгів без відповідника (завжди 0 у виконаному переносі: вони відмовляють).</param>
public sealed record VersionMigrationRunResult(
    string ToVersion, int DocumentCount, long TransferredValues, bool AlreadyMigrated,
    int MappingsRemapped = 0, int MappingsUnmapped = 0)
{
    /// <summary>F183: the columns with typed numbers the next load may replace; <c>null</c> - none.</summary>
    public IReadOnlyList<string>? TypedNotRecognised { get; init; }

    /// <summary>B09: paused mappings of the sources that stay on the columns of the old version: the new one does not have them.</summary>
    public int PausedMappingsLeft { get; init; }
}

/// <summary>Стадії переносу, які сховище називає приймачу прогресу.</summary>
public static class VersionMigrationStages
{
    /// <summary>Значення комірок і рядки таблиць (переклад колонок, видалення зниклих).</summary>
    public const string Cells = "cells";

    /// <summary>Екземпляри таблиць.</summary>
    public const string Instances = "instances";

    /// <summary>Нові рядки, яких у старій версії не було.</summary>
    public const string NewRows = "newRows";

    /// <summary>Шапка документів.</summary>
    public const string Header = "header";

    /// <summary>Індекс пошуку.</summary>
    public const string Index = "index";

    /// <summary>Склад документа й робочий процес.</summary>
    public const string Workflow = "workflow";

    /// <summary>Результати валідації.</summary>
    public const string Validation = "validation";

    /// <summary>Перемикання версії проєкту.</summary>
    public const string Finish = "finish";
}

/// <summary>
/// Приймач прогресу всередині сховища переносу: після кожної команди (пачки).
/// </summary>
/// <param name="stage">Стадія (<see cref="VersionMigrationStages"/>).</param>
/// <param name="stepsDone">Скільки кроків завершено ДО поточної команди.</param>
/// <param name="steps">Кроків усього.</param>
/// <param name="changedRows">Скільки рядків змінено в поточному кроці досі (пачкові кроки); 0 — для одиничних.</param>
/// <param name="ct">Токен скасування.</param>
public delegate Task VersionMigrationStepReporter(
    string stage, int stepsDone, int steps, long changedRows, CancellationToken ct);

/// <summary>
/// Приймач прогресу фонового переносу: відсоток і структурований ключ повідомлення (<c>jobs.migrate*</c>).
/// </summary>
/// <param name="percent">Відсоток 0–100.</param>
/// <param name="messageKey">Ключ каталогу.</param>
/// <param name="parameters">Параметри підстановки; <c>null</c> — без них.</param>
/// <param name="ct">Токен скасування.</param>
public delegate Task VersionMigrationProgressReporter(
    int percent, string messageKey, IReadOnlyDictionary<string, string>? parameters, CancellationToken ct);
