// src/Ecr.Infrastructure/Persistence/SqlConflict.cs
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Виявляє конфлікт унікального ключа/індексу всередині <see cref="DbUpdateException"/>.
/// </summary>
/// <remarks>
/// ⛔ Спільний виніс із <c>RowStore.IsRowKeyConflict</c> (Q-245): та сама умова
/// стояла ОДНИМ примірником на весь клас конфлікту (гонитва двох одночасних
/// вставок на той самий унікальний ключ/код — TOCTOU без атомарності, Q-241),
/// а виявилося, що клас той самий і за межами <c>doc.TableRow</c> — роль
/// (<c>UQ_Role</c>), проєкт (<c>UQ_Project_Code</c>) і запис довідника
/// (<c>UQ_RegistryEntry</c>) падали ГОЛИМ <c>500</c> тим самим шляхом: другий
/// із двох одночасних запитів на той самий код проходить перевірку
/// «дублікат уже існує?», прочитану на початку обробки, і лише власна вставка
/// в БАЗУ ловить справжній дублікат — непіймано.
///
/// 2601 — «Cannot insert duplicate key row... with unique index»; 2627 —
/// «Violation of UNIQUE KEY constraint». SQL Server розрізняє їх залежно від
/// того, чи індекс сам є обмеженням (<c>CONSTRAINT</c>) — тут це не має
/// значення: обидва коди означають РІВНО те саме «дублікат ключа», і
/// залежність від внутрішньої деталі СУБД (яким саме шляхом вона оголосила
/// порушення) зробила б перевірку крихкою до версії сервера.
/// </remarks>
internal static class SqlConflict
{
    /// <summary>"Violation of PRIMARY KEY / UNIQUE KEY constraint".</summary>
    public const int DuplicateKeyNumber = 2627;

    /// <summary>
    /// <c>true</c> — виняток стався через порушення унікального
    /// ключа/індексу, а не з іншої причини (обірваний зв'язок, тайм-аут,
    /// невідповідність типу даних тощо), яку краще лишити необробленим
    /// <c>500</c> із <c>CorrelationId</c>, ніж вигадати їй чисту відповідь.
    /// </summary>
    public static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 2601 or 2627 };

    /// <summary>
    /// <c>true</c> — порушення унікальності саме НА ЦЬОМУ індексі/обмеженні (T2-03).
    /// </summary>
    /// <remarks>
    /// ⚠ Ім'я індексу стоїть у тексті <c>SqlException.Message</c> («…with unique index
    /// 'UQ_…'»). Назва індексу в повідомленні СУБД не локалізується (на відміну від
    /// самого речення), тож перевірка за ім'ям — не те крихке розбирання тексту, про яке
    /// попереджає <c>UnitOfWork.TryMapDuplicateKey</c>; вона лише ЗВУЖУЄ відповідність за
    /// типом сутності, щоб інший унікальний індекс тієї ж сутності не мапився хибно.
    /// </remarks>
    public static bool ViolatesIndex(DbUpdateException ex, string indexName)
        => ex.InnerException is SqlException { Number: 2601 or 2627 } sql
           && sql.Message.Contains(indexName, StringComparison.Ordinal);

    /// <summary>
    /// ✎ B150: <c>true</c> — 13535, «transaction time was earlier than period start time» на системно-версійованій
    /// таблиці: дві одночасні транзакції змінюють той самий рядок, і та, що ПОЧАЛАСЬ раніше, пише після пізнішої.
    /// </summary>
    /// <remarks>
    /// Це гонитва «одночасна зміна» того самого рядка — той самий клас, що й <c>DbUpdateConcurrencyException</c>:
    /// відповідь — 409 <c>concurrentChange</c>, повторний запит прочитає новий стан. Помічено на
    /// <c>dic.RegistryEntry</c> (вікно чинності, двічі одночасно); правило не прив'язане до таблиці.
    /// </remarks>
    public static bool IsTemporalPeriodRace(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 13535 };
}
