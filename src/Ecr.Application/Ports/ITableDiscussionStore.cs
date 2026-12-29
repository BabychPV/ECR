// src/Ecr.Application/Ports/ITableDiscussionStore.cs
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ P-1129-ACCESS (порція 6, AC-2): адреса чату — код таблиці, а коли він у версії шаблону НЕОДНОЗНАЧНИЙ (<c>T7_00</c> у
/// двох аркушах) — пара «аркуш, таблиця»: чати таблиць з однаковим кодом не змішуються.
/// </summary>
/// <remarks>
/// ⚠ Без міграції: <c>doc.TableDiscussionMessage.SheetCode</c> (порція 1) розрізняє повідомлення, а рядки зведення й
/// «прочитано» (ключ — лише код) неоднозначної таблиці мають складений код <see cref="StateCode"/>. <c>@</c> у кодах
/// шаблону не буває (<c>EcrCode</c>), тож із кодом іншої таблиці він не збігається.
/// </remarks>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="SheetCode">Код аркуша — лише для неоднозначного коду; <c>null</c> — досить коду таблиці.</param>
public readonly record struct TableChatKey(string TableCode, string? SheetCode = null)
{
    private const int MaxCode = 64;

    /// <summary>Код рядка зведення/«прочитано».</summary>
    public string StateCode
    {
        get
        {
            if (SheetCode is null)
            {
                return TableCode;
            }

            var full = TableCode + "@" + SheetCode;
            if (full.Length <= MaxCode)
            {
                return full;
            }

            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full));
            return TableCode[..Math.Min(TableCode.Length, 30)] + "@" + Convert.ToHexString(hash, 0, 16);
        }
    }

    /// <summary>Однозначний код таблиці.</summary>
    /// <param name="tableCode">Код.</param>
    public static implicit operator TableChatKey(string tableCode) => new(tableCode);

    /// <summary>Однозначний код таблиці.</summary>
    /// <param name="tableCode">Код.</param>
    public static TableChatKey FromString(string tableCode) => new(tableCode);
}

/// <summary>Рядок підсумку чату таблиці.</summary>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="Total">Живих повідомлень.</param>
/// <param name="Unread">Чужих живих після позначки «прочитано».</param>
/// <param name="LastAt">Час останнього живого.</param>
/// <param name="LastMessageId">Найбільший id чату.</param>
/// <param name="MentionedMe">Є непрочитана згадка читача.</param>
/// <param name="Revision">Ревізія чату (<c>doc.TableDiscussion.Revision</c>): росте на кожне нове, правлене й видалене.</param>
/// <param name="SheetCopyKey">TC02: чат копії аркуша (<c>doc.DocumentSheet.Id</c> копії); 0 — оригінал.</param>
/// <param name="SheetCode">✎ Порція 6: аркуш — лише для неоднозначного коду таблиці.</param>
public sealed record TableDiscussionSummaryRow(
    string TableCode, int Total, int Unread, DateTime? LastAt, long LastMessageId, bool MentionedMe, long Revision,
    long SheetCopyKey = 0, string? SheetCode = null);

/// <summary>Повідомлення з іменем автора для відповіді.</summary>
public sealed record TableDiscussionMessageRow(
    long Id, string TableCode, int PeriodKey, int AuthorUserId, string AuthorName, string Body,
    DateTime CreatedAt, DateTime? EditedAt, DateTime? DeletedAt);

/// <summary>Ревізія й межі чату для відповіді та ETag.</summary>
/// <param name="Revision">Ревізія (0 — чат ще не існує).</param>
/// <param name="LastMessageId">Найбільший id чату.</param>
public sealed record TableDiscussionStateRow(long Revision, long LastMessageId);

/// <summary>Згадка для «Моїх задач».</summary>
public sealed record TableDiscussionMentionRow(
    long MessageId, long DocumentId, string TableCode, int PeriodKey, int AuthorUserId, string AuthorName,
    string Body, DateTime CreatedAt, long SheetCopyKey = 0, string? SheetCode = null);

/// <summary>
/// Сховище чатів таблиць. Читання — без відстеження; запис іде в транзакції викликача (<see cref="IUnitOfWork"/>).
/// </summary>
/// <remarks>
/// TC02: чат — це трійка (документ, код таблиці, <c>sheetCopyKey</c>): 0 — оригінал, інакше <c>doc.DocumentSheet.Id</c> копії.
/// ⛔ Порт нічого не знає про права: усі рішення про доступ приймає обробник ДО звернення сюди. Порт не торкається
/// комірок, розрахунків і станів — лише <c>doc.TableDiscussion*</c>.
/// </remarks>
public interface ITableDiscussionStore
{
    /// <summary>
    /// Підсумок чатів документа — ОДНА команда до бази: таблиці <paramref name="fullCodes"/> читаються зі зведень
    /// (всі періоди), таблиці <paramref name="periodRestricted"/> (код → дозволені періоди) — з повідомлень дозволених періодів.
    /// </summary>
    public Task<IReadOnlyList<TableDiscussionSummaryRow>> SummaryAsync(
        long documentId, IReadOnlyCollection<string> fullCodes,
        IReadOnlyDictionary<string, IReadOnlyCollection<int>> periodRestricted, int userId, CancellationToken ct);

    /// <summary>
    /// ✎ Порція 6: підсумок чатів таблиць з НЕОДНОЗНАЧНИМ кодом — за повідомленнями (<c>SheetCode</c>); чат → дозволені
    /// періоди (<c>null</c> — усі). Без повідомлень у цих кодах — один запит.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="chats">Видимі читачеві чати.</param>
    /// <param name="userId">Читач.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<TableDiscussionSummaryRow>> AmbiguousSummaryAsync(
        long documentId, IReadOnlyDictionary<TableChatKey, IReadOnlyCollection<int>?> chats, int userId, CancellationToken ct);

    /// <summary>Періоди документа (за його екземплярами таблиць) — для ролей, звужених періодами.</summary>
    public Task<IReadOnlyList<int>> DocumentPeriodsAsync(long documentId, CancellationToken ct);

    /// <summary>Ревізія чату (один пошук за ключем); немає — ревізія 0.</summary>
    public Task<TableDiscussionStateRow> GetStateAsync(long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct);

    /// <summary>
    /// The same of the messages of these periods alone: what is written, edited or deleted in another period changes neither number. One command.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="chat">Chat.</param>
    /// <param name="sheetCopyKey">Copy of the sheet; 0 - the original.</param>
    /// <param name="periods">Periods.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<TableDiscussionStateRow> StateOfPeriodsAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, IReadOnlyCollection<int> periods, CancellationToken ct);

    /// <summary>Позначка «прочитано до» користувача (0 — не було).</summary>
    public Task<long> GetLastReadAsync(int userId, long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct);

    /// <summary>
    /// Повідомлення: <paramref name="after"/> — за зростанням id; інакше найновіші (або старіші за <paramref name="before"/>)
    /// за спаданням. Береться <paramref name="take"/> рядків.
    /// </summary>
    public Task<IReadOnlyList<TableDiscussionMessageRow>> ListAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, long? before, long? after, int? periodKey,
        IReadOnlyCollection<int>? allowedPeriods, int take, CancellationToken ct);

    /// <summary>Повідомлення автора з цим <c>clientMessageId</c> у цьому чаті (повтор POST); <c>null</c> — немає.</summary>
    public Task<TableDiscussionMessageRow?> FindByClientIdAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, int authorUserId, Guid clientMessageId, CancellationToken ct);

    /// <summary>Найбільший id повідомлення чату, видимий читачеві (у дозволених періодах; <c>null</c> — усі).</summary>
    public Task<long> MaxVisibleIdAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, IReadOnlyCollection<int>? allowedPeriods, CancellationToken ct);

    /// <summary>Згадані користувачі за повідомленнями (id → користувачі).</summary>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<int>>> MentionsAsync(
        IReadOnlyCollection<long> messageIds, CancellationToken ct);

    /// <summary>Імена активних і неактивних користувачів за id.</summary>
    public Task<IReadOnlyDictionary<int, string>> UserNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>
    /// Непрочитані згадки користувача, найновіші першими (до <paramref name="take"/>); <paramref name="beforeMessageId"/> - only those older than
    /// this message, <c>null</c> - from the newest one.
    /// </summary>
    public Task<IReadOnlyList<TableDiscussionMentionRow>> MyMentionsAsync(int userId, long? beforeMessageId, int take, CancellationToken ct);

    // ── запис (у транзакції викликача) ─────────────────────────────────────────────

    /// <summary>Зведення чату під блокуванням оновлення; створює, якщо немає.</summary>
    public Task<TableDiscussionState> LockStateAsync(long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct);

    /// <summary>Повідомлення під блокуванням оновлення; <c>null</c> — немає в цьому чаті.</summary>
    public Task<TableDiscussionMessage?> FindMessageForUpdateAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, long messageId, CancellationToken ct);

    /// <summary>Додає нове повідомлення до контексту (id з'явиться після <c>SaveChanges</c>).</summary>
    public void Add(TableDiscussionMessage message);

    /// <summary>Замінює згадки повідомлення (старі прибираються, нові додаються); повертає ЩОЙНО додані користувачі.</summary>
    public Task<IReadOnlyList<int>> ReplaceMentionsAsync(
        TableDiscussionMessage message, IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>Прибирає всі згадки повідомлення (видалення).</summary>
    public Task RemoveMentionsAsync(long messageId, CancellationToken ct);

    /// <summary>Час останнього живого повідомлення чату (після зміни); <c>null</c> — живих немає.</summary>
    public Task<DateTime?> LastLiveAtAsync(long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct);

    /// <summary>Піднімає «прочитано до» й знімає згадки користувача до цього повідомлення.</summary>
    public Task MarkReadAsync(
        int userId, long documentId, TableChatKey chat, long sheetCopyKey, long upTo, CancellationToken ct);
}
