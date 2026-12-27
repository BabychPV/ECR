// src/Ecr.Application/Documents/Dto/PatchCellsResponse.cs
namespace Ecr.Application.Documents.Dto;

/// <summary>Результат пакетної зміни.</summary>
/// <param name="AppliedCells">Скільки комірок записано.</param>
/// <param name="RowVersions">
/// Нові версії рядків, зачеплених цим запитом (оновлені й створені), а НЕ всієї таблиці: <c>RowKey</c> →
/// <c>rowversion</c> у Base64 (<c>Convert.ToBase64String</c>), не hex. Клієнт зливає їх у свій кеш версій. Base64 розрізняє регістр: клієнт повертає значення в <c>baseVersion</c> дослівно, а сервер порівнює
/// його <c>Ordinal</c> — переписане в нижній чи верхній регістр, воно дало б хибний конфлікт <c>409</c>.
/// </param>
/// <param name="Validation">Результати валідації рівнів, які не блокують запис (R-B3).</param>
/// <param name="OutOfWindow">
/// Адреси <c>rowKey:columnCode</c> комірок, записаних за політикою <c>Warn</c>
/// поза вікном доступу (<c>ФВ-2.16</c>, <c>D-239</c>): у журналі вони
/// позначені <c>IsOutOfWindow</c>. Порожній — таких не було.
/// </param>
/// <param name="RecalculationJobId">
/// Ідентифікатор поставленої задачі перерахунку формул; <c>null</c> —
/// перерахунку НЕ поставлено (`BE-05`).
/// </param>
/// <param name="ComputedCells">
/// HSE401: ПЕРЕГЛЯД результатів рядково-локальних формул для відредагованих рядків (≤ 20), щоб похідні колонки
/// (Компонент/Фаза за кодом забруднювача) з'являлися одразу. Лише для вигляду: єдине джерело істини - фоновий
/// перерахунок (<c>RecalculationJobId</c>); <c>null</c> - перегляду немає.
/// </param>
/// <param name="LeftOut">F13: new rows that approved months do not take; <c>null</c> - every month takes them.</param>
/// <remarks>
/// ⛔ <c>RecalculationJobId</c> існує тому, що без нього клієнт міг лише
/// вгадувати таймером, коли обчислені колонки оновляться: відповідь казала
/// «записано», а про асинхронний перерахунок не казала нічого
/// (`useCellPatch.applyPatchLocally` прямо називав це другою половиною
/// `CL-01`, заблокованою серверною зміною).
///
/// ⚠ <c>null</c> — ЧЕСНА відповідь, а не «немає даних»: відповіді на таблиці
/// книги (імпорт, `DAT-05`) ідентифікатора не несуть — одну задачу на всю книгу
/// ставить <c>ExcelImporter</c> (у транзакції книги або після її коміту,
/// MI-02 (в)), і назвати її від імені окремої таблиці означало б збрехати.
/// Порожній рядок у цьому місці був би гіршим за <c>null</c>: клієнт пішов би
/// опитувати <c>GET /jobs/</c> без сегмента.
/// </remarks>
public sealed record PatchCellsResponse(
    int AppliedCells,
    IReadOnlyDictionary<string, string> RowVersions,
    IReadOnlyList<ValidationMessageDto> Validation,
    string? RecalculationJobId = null,
    IReadOnlyList<string>? OutOfWindow = null,
    IReadOnlyList<ComputedCellDto>? ComputedCells = null,
    RowsLeftOutDto? LeftOut = null);

/// <summary>Обчислена комірка перегляду рядково-локальних формул (HSE401).</summary>
/// <param name="RowKey">Рядок.</param>
/// <param name="ColumnCode">Колонка-ціль формули.</param>
/// <param name="Value">Значення в тій самій формі, що й комірка зрізу; <c>null</c> - комірку очищено.</param>
public sealed record ComputedCellDto(string RowKey, string ColumnCode, object? Value);

/// <summary>Повідомлення валідації.</summary>
/// <param name="Severity">Рівень: <c>Info</c>/<c>Warning</c>/<c>Error</c>.</param>
/// <param name="RuleCode">Код правила з <c>cfg.ValidationRule</c>.</param>
/// <param name="Message">Локалізований текст.</param>
/// <param name="RowKey">Рядок, якого стосується; <c>null</c> — рівень таблиці.</param>
/// <param name="ColumnCode">Колонка; <c>null</c> — рівень рядка.</param>
/// <param name="Methodologies">
/// ✎ 25.11: для <c>ECR-CALC-0437</c> — коди методологій, яким потрібна колонка (одне повідомлення на рядок і
/// колонку); клієнт зводить їх по колонці. <c>null</c> — для решти правил.
/// </param>
public sealed record ValidationMessageDto(
    string Severity,
    string RuleCode,
    string Message,
    string? RowKey,
    string? ColumnCode,
    IReadOnlyList<string>? Methodologies = null);
