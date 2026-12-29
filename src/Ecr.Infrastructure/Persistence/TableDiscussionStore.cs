// src/Ecr.Infrastructure/Persistence/TableDiscussionStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ITableDiscussionStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⛔ Торкається лише <c>doc.TableDiscussion*</c> (і читає імена з <c>sec.User</c>, періоди з <c>doc.TableInstance</c>).
/// Жодного запису в комірки, розрахунки чи стани. Блокування — <c>UPDLOCK, HOLDLOCK</c> на ключі зведення: двоє, що
/// одночасно пишуть у ще не існуючий чат, серіалізуються діапазонним замком, а ревізія зростає без втрат.
/// </remarks>
public class TableDiscussionStore(EcrDbContext db) : ITableDiscussionStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<TableDiscussionSummaryRow>> SummaryAsync(
        long documentId, IReadOnlyCollection<string> fullCodes,
        IReadOnlyDictionary<string, IReadOnlyCollection<int>> periodRestricted, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fullCodes);
        ArgumentNullException.ThrowIfNull(periodRestricted);

        var full = fullCodes.ToList();

        // Таблиці з повним доступом: зведення (всього, останнє) + вказівник прочитаного РАЗ НА ТАБЛИЦЮ (OUTER APPLY TOP(1))
        // + лічильник непрочитаного по індексу чату. ⚠ Не виносити lastRead в `let` усередину предиката Count: EF інлайнить
        // його, і підзапит виконується для КОЖНОГО повідомлення (AN-155a: 33 354 читання на 82 x 200 проти 709).
        var fullQuery =
            from s in db.TableDiscussions.AsNoTracking()
            where s.DocumentId == documentId && s.MessageCount > 0 && full.Contains(s.TableDefCode)
            from lr in db.TableDiscussionReads
                .Where(r => r.UserId == userId && r.DocumentId == documentId && r.TableDefCode == s.TableDefCode
                            && r.SheetCopyKey == s.SheetCopyKey)
                .OrderBy(r => r.UserId) // ключ унікальний (≤ 1 рядок); OrderBy лише для детермінізму TOP(1), EfWarningGuard
                .Select(r => (long?)r.LastReadMessageId).Take(1).DefaultIfEmpty()
            select new SummaryShape
            {
                Code = s.TableDefCode,
                Total = s.MessageCount,
                Unread = db.TableDiscussionMessages.Count(m =>
                    m.DocumentId == documentId && m.TableDefCode == s.TableDefCode && m.SheetCopyKey == s.SheetCopyKey
                    && m.Id > (lr ?? 0L) && m.AuthorUserId != userId && m.DeletedAt == null),
                LastAt = s.LastMessageAt,
                LastId = s.LastMessageId,
                Mentioned = db.TableDiscussionMentions.Any(x =>
                    x.UserId == userId && x.DocumentId == documentId && x.TableDefCode == s.TableDefCode
                    && x.SheetCopyKey == s.SheetCopyKey),
                Revision = s.Revision,
                CopyKey = s.SheetCopyKey,
            };

        if (periodRestricted.Count == 0)
        {
            return ToRows(await fullQuery.ToListAsync(ct).ConfigureAwait(false));
        }

        // Таблиці, видимі лише в частині періодів: рахуємо з повідомлень дозволених періодів (та сама команда: UNION ALL).
        var codes = periodRestricted.Keys.ToList();
        var pairs = periodRestricted
            .SelectMany(p => p.Value.Select(period => p.Key + "|" + period.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();

#pragma warning disable CA1305 // ToString() транслюється EF у CAST(... AS nvarchar), культура не береться
        var narrowedQuery =
            from m in Counted(db.TableDiscussionMessages.AsNoTracking()
                .Where(m => m.DocumentId == documentId && codes.Contains(m.TableDefCode)
                            && pairs.Contains(m.TableDefCode + "|" + m.PeriodKey.ToString())))
            join r in db.TableDiscussionReads.Where(r => r.UserId == userId && r.DocumentId == documentId)
                on new { m.TableDefCode, m.SheetCopyKey } equals new { r.TableDefCode, r.SheetCopyKey } into reads
            from rd in reads.DefaultIfEmpty()
            group new { m.Id, m.AuthorUserId, m.CreatedAt, m.IsLive, m.Changes, Read = rd == null ? 0L : rd.LastReadMessageId }
                by new { m.TableDefCode, m.SheetCopyKey }
            into g
            where g.Count(x => x.IsLive) > 0
            select new SummaryShape
            {
                Code = g.Key.TableDefCode,
                CopyKey = g.Key.SheetCopyKey,
                Total = g.Count(x => x.IsLive),
                Unread = g.Count(x => x.IsLive && x.Id > x.Read && x.AuthorUserId != userId),
                LastAt = g.Max(x => x.IsLive ? (DateTime?)x.CreatedAt : null),
                LastId = g.Max(x => x.Id),
                Mentioned = db.TableDiscussionMentions.Any(x => x.UserId == userId && x.DocumentId == documentId
                    && x.TableDefCode == g.Key.TableDefCode && x.SheetCopyKey == g.Key.SheetCopyKey
                    && db.TableDiscussionMessages.Any(mm => mm.Id == x.MessageId && mm.DeletedAt == null
                        && pairs.Contains(mm.TableDefCode + "|" + mm.PeriodKey.ToString()))),

                // That of these periods, the same as the page has (StateOfPeriodsAsync).
                Revision = g.Sum(x => x.Changes),
            };

#pragma warning restore CA1305

        return ToRows(await fullQuery.Concat(narrowedQuery).ToListAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The messages with the number of their changes. The sum of it is the revision of any part of a chat: it grows with every new, edited and deleted
    /// message of the part, whatever happens in the rest. An edit counts by its moment, so a second edit counts as well.
    /// </summary>
    private static IQueryable<CountedMessage> Counted(IQueryable<TableDiscussionMessage> messages)
        => messages.Select(m => new CountedMessage
        {
            Id = m.Id,
            TableDefCode = m.TableDefCode,
            SheetCode = m.SheetCode,
            SheetCopyKey = m.SheetCopyKey,
            PeriodKey = m.PeriodKey,
            AuthorUserId = m.AuthorUserId,
            CreatedAt = m.CreatedAt,
            IsLive = m.DeletedAt == null,

            // An edit is possible only for some minutes (TableDiscussionMessage.EditWindow), so the milliseconds fit.
            Changes = 1L + (m.DeletedAt == null ? 0L : 1L)
                + (m.EditedAt == null ? 0L : 1L + EF.Functions.DateDiffMillisecond(m.CreatedAt, m.EditedAt.Value)),
        });

    /// <summary>A message as <see cref="Counted"/> gives it.</summary>
    private sealed class CountedMessage
    {
        public long Id { get; init; }

        public string TableDefCode { get; init; } = null!;

        public string? SheetCode { get; init; }

        public long SheetCopyKey { get; init; }

        public int PeriodKey { get; init; }

        public int AuthorUserId { get; init; }

        public DateTime CreatedAt { get; init; }

        public bool IsLive { get; init; }

        public long Changes { get; init; }
    }

    /// <summary>Повідомлення чату: код таблиці, копія і — для неоднозначного коду — аркуш.</summary>
    private IQueryable<TableDiscussionMessage> Messages(long documentId, TableChatKey chat, long sheetCopyKey)
        => db.TableDiscussionMessages.AsNoTracking()
            .Where(m => m.DocumentId == documentId && m.TableDefCode == chat.TableCode && m.SheetCopyKey == sheetCopyKey)
            .Where(OfSheet(chat));

    /// <summary>
    /// ⛔ Порція 6 (AC-2): неоднозначний код — лише повідомлення СВОГО аркуша; рядок без аркуша (до міграції, бекфіл не
    /// визначив) у такому чаті не показується (закрито). Однозначний код — усі, як доти.
    /// </summary>
    private static System.Linq.Expressions.Expression<Func<TableDiscussionMessage, bool>> OfSheet(TableChatKey chat)
        => chat.SheetCode is { } sheet ? m => m.SheetCode == sheet : m => true;

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableDiscussionSummaryRow>> AmbiguousSummaryAsync(
        long documentId, IReadOnlyDictionary<TableChatKey, IReadOnlyCollection<int>?> chats, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chats);

        var codes = chats.Keys.Select(k => k.TableCode).Distinct(StringComparer.Ordinal).ToArray();
        var messages = await Counted(db.TableDiscussionMessages.AsNoTracking()
                .Where(m => m.DocumentId == documentId && codes.Contains(m.TableDefCode) && m.SheetCode != null))
            .ToListAsync(ct).ConfigureAwait(false);

        // Пара за порівнянням коду БЕЗ урахування регістру бази не потрібна: код аркуша в повідомленні — той, що в шаблоні.
        var visible = messages
            .Where(m => chats.TryGetValue(new TableChatKey(m.TableDefCode, m.SheetCode), out var periods)
                        && (periods is null || periods.Contains(m.PeriodKey)))
            .ToList();
        if (visible.Count == 0)
        {
            return [];
        }

        var stateCodes = chats.Keys.Select(k => k.StateCode).ToArray();
        var reads = await db.TableDiscussionReads.AsNoTracking()
            .Where(r => r.UserId == userId && r.DocumentId == documentId && stateCodes.Contains(r.TableDefCode))
            .ToDictionaryAsync(r => (r.TableDefCode, r.SheetCopyKey), r => r.LastReadMessageId, ct).ConfigureAwait(false);
        var revisions = await db.TableDiscussions.AsNoTracking()
            .Where(s => s.DocumentId == documentId && stateCodes.Contains(s.TableDefCode))
            .ToDictionaryAsync(s => (s.TableDefCode, s.SheetCopyKey), s => s.Revision, ct).ConfigureAwait(false);
        var mentioned = (await db.TableDiscussionMentions.AsNoTracking()
            .Where(x => x.UserId == userId && x.DocumentId == documentId && codes.Contains(x.TableDefCode))
            .Select(x => x.MessageId)
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet();

        return [.. visible
            .GroupBy(m => (Key: new TableChatKey(m.TableDefCode, m.SheetCode), m.SheetCopyKey))
            .Where(g => g.Any(m => m.IsLive))
            .Select(g =>
            {
                var state = (g.Key.Key.StateCode, g.Key.SheetCopyKey);
                var lastRead = reads.GetValueOrDefault(state);
                return new TableDiscussionSummaryRow(
                    g.Key.Key.TableCode, g.Count(m => m.IsLive), g.Count(m => m.IsLive && m.Id > lastRead && m.AuthorUserId != userId),
                    g.Where(m => m.IsLive).Max(m => m.CreatedAt), g.Max(m => m.Id), g.Any(m => m.IsLive && mentioned.Contains(m.Id)),
                    chats[g.Key.Key] is null ? revisions.GetValueOrDefault(state) : g.Sum(m => m.Changes), g.Key.SheetCopyKey, g.Key.Key.SheetCode);
            })];
    }

    private static List<TableDiscussionSummaryRow> ToRows(List<SummaryShape> shapes)
        => [.. shapes.Select(s => new TableDiscussionSummaryRow(s.Code, s.Total, s.Unread, s.LastAt, s.LastId, s.Mentioned, s.Revision, s.CopyKey))];

    /// <summary>Форма рядка підсумку для SQL: об'єднання (UNION ALL) вимагає однакової проєкції в обох запитах.</summary>
    private sealed class SummaryShape
    {
        public string Code { get; init; } = null!;

        public int Total { get; init; }

        public int Unread { get; init; }

        public DateTime? LastAt { get; init; }

        public long LastId { get; init; }

        public bool Mentioned { get; init; }

        public long Revision { get; init; }

        public long CopyKey { get; init; }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> DocumentPeriodsAsync(long documentId, CancellationToken ct)
        => await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId)
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<TableDiscussionStateRow> GetStateAsync(long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct)
    {
        var code = chat.StateCode;
        var row = await db.TableDiscussions.AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.TableDefCode == code && s.SheetCopyKey == sheetCopyKey)
            .Select(s => new TableDiscussionStateRow(s.Revision, s.LastMessageId))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is not null || chat.SheetCode is null)
        {
            return row ?? new TableDiscussionStateRow(0, 0);
        }

        // ✎ Порція 6: код став неоднозначним після переносу версії — зведення пари ще немає, а повідомлення вже є.
        var last = await Messages(documentId, chat, sheetCopyKey)
            .Select(m => (long?)m.Id).MaxAsync(ct).ConfigureAwait(false) ?? 0;
        return new TableDiscussionStateRow(0, last);
    }

    /// <inheritdoc />
    public async Task<TableDiscussionStateRow> StateOfPeriodsAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, IReadOnlyCollection<int> periods, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periods);
        var these = periods.ToList();
        return await Counted(Messages(documentId, chat, sheetCopyKey).Where(m => these.Contains(m.PeriodKey)))
            .GroupBy(_ => 1)
            .Select(g => new TableDiscussionStateRow(g.Sum(m => m.Changes), g.Max(m => m.Id)))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? new TableDiscussionStateRow(0, 0);
    }

    /// <inheritdoc />
    public async Task<long> GetLastReadAsync(
        int userId, long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct)
    {
        var code = chat.StateCode;
        return await db.TableDiscussionReads.AsNoTracking()
            .Where(r => r.UserId == userId && r.DocumentId == documentId && r.TableDefCode == code
                        && r.SheetCopyKey == sheetCopyKey)
            .Select(r => r.LastReadMessageId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableDiscussionMessageRow>> ListAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, long? before, long? after, int? periodKey,
        IReadOnlyCollection<int>? allowedPeriods, int take, CancellationToken ct)
    {
        var query = Messages(documentId, chat, sheetCopyKey);

        if (allowedPeriods is not null)
        {
            var allowed = allowedPeriods.ToList();
            query = query.Where(m => allowed.Contains(m.PeriodKey));
        }

        if (periodKey is { } period)
        {
            query = query.Where(m => m.PeriodKey == period);
        }

        query = after is { } afterId
            ? query.Where(m => m.Id > afterId).OrderBy(m => m.Id)
            : (before is { } beforeId ? query.Where(m => m.Id < beforeId) : query).OrderByDescending(m => m.Id);

        return await (
            from m in query.Take(take)
            join u in db.Users.AsNoTracking() on m.AuthorUserId equals u.Id
            select new TableDiscussionMessageRow(
                m.Id, m.TableDefCode, m.PeriodKey, m.AuthorUserId, u.DisplayName, m.Body,
                m.CreatedAt, m.EditedAt, m.DeletedAt))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TableDiscussionMessageRow?> FindByClientIdAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, int authorUserId, Guid clientMessageId, CancellationToken ct)
        => await (
            from m in Messages(documentId, chat, sheetCopyKey)
            where m.AuthorUserId == authorUserId
                  && m.ClientMessageId == clientMessageId
            join u in db.Users.AsNoTracking() on m.AuthorUserId equals u.Id
            select new TableDiscussionMessageRow(
                m.Id, m.TableDefCode, m.PeriodKey, m.AuthorUserId, u.DisplayName, m.Body,
                m.CreatedAt, m.EditedAt, m.DeletedAt))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<long> MaxVisibleIdAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, IReadOnlyCollection<int>? allowedPeriods, CancellationToken ct)
    {
        var query = Messages(documentId, chat, sheetCopyKey);

        if (allowedPeriods is not null)
        {
            var allowed = allowedPeriods.ToList();
            query = query.Where(m => allowed.Contains(m.PeriodKey));
        }

        return await query.Select(m => (long?)m.Id).MaxAsync(ct).ConfigureAwait(false) ?? 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<int>>> MentionsAsync(
        IReadOnlyCollection<long> messageIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<int>>();
        }

        var ids = messageIds.ToList();
        var rows = await db.TableDiscussionMentions.AsNoTracking()
            .Where(x => ids.Contains(x.MessageId))
            .Select(x => new { x.MessageId, x.UserId })
            .ToListAsync(ct).ConfigureAwait(false);

        return rows.GroupBy(x => x.MessageId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<int>)[.. g.Select(x => x.UserId).Order()]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string>> UserNamesAsync(IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        var ids = userIds.Distinct().ToList();
        return await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableDiscussionMentionRow>> MyMentionsAsync(
        int userId, long? beforeMessageId, int take, CancellationToken ct)
    {
        var before = beforeMessageId ?? long.MaxValue;
        return await (
            from x in db.TableDiscussionMentions.AsNoTracking()
            where x.UserId == userId && x.MessageId < before
            join m in db.TableDiscussionMessages.AsNoTracking() on x.MessageId equals m.Id
            where m.DeletedAt == null
            join u in db.Users.AsNoTracking() on m.AuthorUserId equals u.Id
            orderby m.Id descending
            select new TableDiscussionMentionRow(
                m.Id, m.DocumentId, m.TableDefCode, m.PeriodKey, m.AuthorUserId, u.DisplayName, m.Body, m.CreatedAt,
                m.SheetCopyKey, m.SheetCode))
            .Take(take)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TableDiscussionState> LockStateAsync(long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct)
    {
        var code = chat.StateCode;
        var state = await db.TableDiscussions
            .FromSql($"SELECT * FROM doc.TableDiscussion WITH (UPDLOCK, HOLDLOCK) WHERE DocumentId = {documentId} AND TableDefCode = {code} AND SheetCopyKey = {sheetCopyKey}")
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (state is null)
        {
            state = new TableDiscussionState(documentId, code, sheetCopyKey);
            if (chat.SheetCode is not null)
            {
                // ✎ Порція 6: перший рядок пари — з уже наявних повідомлень (код став неоднозначним після переносу версії).
                var known = await Messages(documentId, chat, sheetCopyKey)
                    .GroupBy(m => 1)
                    .Select(g => new
                    {
                        Live = g.Count(m => m.DeletedAt == null),
                        LastId = g.Max(m => m.Id),
                        LastAt = g.Max(m => m.DeletedAt == null ? (DateTime?)m.CreatedAt : null),
                    })
                    .ToListAsync(ct).ConfigureAwait(false);
                if (known is [var k])
                {
                    state.StartFrom(k.Live, k.LastId, k.LastAt);
                }
            }

            db.TableDiscussions.Add(state);
        }

        return state;
    }

    /// <inheritdoc />
    public Task<TableDiscussionMessage?> FindMessageForUpdateAsync(
        long documentId, TableChatKey chat, long sheetCopyKey, long messageId, CancellationToken ct)
        => db.TableDiscussionMessages
            .FromSql($"SELECT * FROM doc.TableDiscussionMessage WITH (UPDLOCK, ROWLOCK) WHERE Id = {messageId} AND DocumentId = {documentId} AND TableDefCode = {chat.TableCode} AND SheetCopyKey = {sheetCopyKey}")
            .Where(OfSheet(chat))
            .OrderBy(m => m.Id)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public virtual void Add(TableDiscussionMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        db.TableDiscussionMessages.Add(message);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ReplaceMentionsAsync(
        TableDiscussionMessage message, IReadOnlyCollection<int> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(userIds);

        var wanted = userIds.Distinct().ToHashSet();
        var existing = await db.TableDiscussionMentions
            .Where(x => x.MessageId == message.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        db.TableDiscussionMentions.RemoveRange(existing.Where(x => !wanted.Contains(x.UserId)));

        var have = existing.Select(x => x.UserId).ToHashSet();
        var added = wanted.Where(u => !have.Contains(u)).Order().ToList();
        db.TableDiscussionMentions.AddRange(added.Select(
            u => new TableDiscussionMention(message.Id, u, message.DocumentId, message.TableDefCode, message.SheetCopyKey)));

        return added;
    }

    /// <inheritdoc />
    public Task RemoveMentionsAsync(long messageId, CancellationToken ct)
        => db.TableDiscussionMentions.Where(x => x.MessageId == messageId).ExecuteDeleteAsync(ct);

    /// <inheritdoc />
    public Task<DateTime?> LastLiveAtAsync(long documentId, TableChatKey chat, long sheetCopyKey, CancellationToken ct)
        => Messages(documentId, chat, sheetCopyKey)
            .Where(m => m.DeletedAt == null)
            .OrderByDescending(m => m.Id)
            .Select(m => (DateTime?)m.CreatedAt)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task MarkReadAsync(
        int userId, long documentId, TableChatKey chat, long sheetCopyKey, long upTo, CancellationToken ct)
    {
        var code = chat.StateCode;
        var read = await db.TableDiscussionReads
            .FromSql($"SELECT * FROM doc.TableDiscussionRead WITH (UPDLOCK, HOLDLOCK) WHERE UserId = {userId} AND DocumentId = {documentId} AND TableDefCode = {code} AND SheetCopyKey = {sheetCopyKey}")
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (read is null)
        {
            db.TableDiscussionReads.Add(new TableDiscussionRead(userId, documentId, code, upTo, sheetCopyKey));
        }
        else
        {
            read.Advance(upTo);
        }

        var mentions = db.TableDiscussionMentions
            .Where(x => x.UserId == userId && x.DocumentId == documentId && x.TableDefCode == chat.TableCode
                        && x.SheetCopyKey == sheetCopyKey && x.MessageId <= upTo);
        if (chat.SheetCode is { } sheet)
        {
            // Згадка несе лише код таблиці: у неоднозначного коду аркуш — з повідомлення.
            mentions = mentions.Where(x => db.TableDiscussionMessages.Any(m => m.Id == x.MessageId && m.SheetCode == sheet));
        }

        await mentions.ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}
