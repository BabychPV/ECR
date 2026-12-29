// src/Ecr.Application/Documents/Discussions/TableDiscussionQueries.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Discussions;

/// <summary>Читання чатів таблиць: підсумок документа, сторінка повідомлень, кандидати у згадки, мої згадки.</summary>
/// <remarks>
/// ⛔ Доступ — те саме рішення, що й зріз таблиці (<see cref="TableDiscussionAccess"/>). Схована таблиця — 404.
/// Роль, звужена періодами, бачить лише повідомлення видимих їй періодів; той самий предикат — у підсумку,
/// «непрочитаному» й згадках.
/// </remarks>
public sealed class TableDiscussionQueries(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    ITableDiscussionStore store,
    IDocumentSheetCopyStore sheetCopies,
    IEditAssignmentManagementStore candidateSource,
    IClock clock,
    IPeriodStore? periods = null)
{
    /// <summary>People offered at once; a longer name narrows the list.</summary>
    private const int MaxMentions = 20;

    /// <summary>Скільки кандидатів перевіряється на одну відповідь (P-7, аудит 2026-11-10).</summary>
    /// <remarks>Кожна перевірка — профіль + видимість + межі (4–10 звернень); 80 = дві сторінки пошуку.</remarks>
    public const int MentionScanBudget = 80;

    /// <summary>
    /// J07: unread mentions looked through for one answer of "my mentions": those the person may not read any more are passed by. Beyond it the
    /// answer says that there are more.
    /// </summary>
    private const int MyMentionsBudget = 1_000;

    /// <summary>Mentions read at once after the first page.</summary>
    private const int NextMentions = 250;

    /// <summary>Підсумок чатів усіх таблиць документа: ОДНА команда до таблиць чату.</summary>
    public async Task<TableDiscussionSummaryDto> GetSummaryAsync(long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, "Document.View", ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        var userId = currentUser.UserId!.Value;

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        // ✎ P-1129-ACCESS (порція 6): неоднозначні коди — окремим підсумком за парою «аркуш, таблиця»; решта — як доти.
        var all = scope.TableCodes();
        var sheetsOf = all.ToDictionary(c => c, scope.SheetCodesOfTableCode, StringComparer.Ordinal);
        var codes = all.Where(c => sheetsOf[c].Count == 1).ToList();
        var byVersion = TableDiscussionAccess.DiffersByVersion(profile, scope);
        List<int>? periods = byVersion ? await PeriodsAsync().ConfigureAwait(false) : null;
        bool InAll(Func<PeriodKey, bool> seen) => periods is null || periods.TrueForAll(p => seen(new PeriodKey(p)));
        var full = codes.Where(c => scope.CanReadTableCode(c) && InAll(p => scope.CanReadTableCodeIn(c, p))).ToList();
        var restricted = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.Ordinal);

        var pairs = all.Where(c => sheetsOf[c].Count > 1)
            .SelectMany(c => sheetsOf[c].Select(s => new TableChatKey(c, s)))
            .ToList();
        var ambiguous = pairs
            .Where(k => scope.CanReadTableCode(k.TableCode, k.SheetCode!) && InAll(p => scope.CanReadTableCodeIn(k.TableCode, k.SheetCode!, p)))
            .ToDictionary(k => k, _ => (IReadOnlyCollection<int>?)null);
        var hiddenPairs = pairs.Where(k => !ambiguous.ContainsKey(k)).ToList();

        var hidden = codes.Except(full, StringComparer.Ordinal).ToList();
        if ((hidden.Count > 0 || hiddenPairs.Count > 0) && (byVersion || TableDiscussionAccess.MayBePeriodRestricted(profile)))
        {
            periods ??= await PeriodsAsync().ConfigureAwait(false);

            foreach (var pair in hiddenPairs)
            {
                var allowed = periods
                    .Where(p => scope.CanReadTableCodeIn(pair.TableCode, pair.SheetCode!, new PeriodKey(p))).ToList();
                if (allowed.Count > 0)
                {
                    ambiguous[pair] = allowed;
                }
            }

            foreach (var code in hidden)
            {
                var allowed = periods.Where(p => scope.CanReadTableCodeIn(code, new PeriodKey(p))).ToList();
                if (allowed.Count > 0)
                {
                    restricted[code] = allowed;
                }
            }
        }

        var rows = full.Count == 0 && restricted.Count == 0
            ? []
            : await store.SummaryAsync(documentId, full, restricted, userId, ct).ConfigureAwait(false);
        if (ambiguous.Count > 0)
        {
            rows = [.. rows, .. await store.AmbiguousSummaryAsync(documentId, ambiguous, userId, ct).ConfigureAwait(false)];
        }

        var canWrite = await TableDiscussionAccess.CanDiscussAsync(access, profile, documentId, ct).ConfigureAwait(false)
            && !await TableDiscussionAccess.IsReadOnlyAsync(candidateSource, documentId, ct).ConfigureAwait(false);

        return new TableDiscussionSummaryDto(
            [.. rows.OrderBy(r => r.TableCode, StringComparer.Ordinal).ThenBy(r => r.SheetCode, StringComparer.Ordinal).ThenBy(r => r.SheetCopyKey).Select(r => new TableDiscussionSummaryItemDto(
                r.TableCode, r.Total, r.Unread, r.LastAt, r.LastMessageId, r.MentionedMe, r.Revision,
                r.SheetCopyKey == 0 ? null : r.SheetCopyKey,
                SummaryKey(r.SheetCode is null ? r.TableCode : r.TableCode + "@" + r.SheetCode, r.SheetCopyKey),
                r.SheetCode))],
            canWrite);

        async Task<List<int>> PeriodsAsync()
            => [.. (await store.DocumentPeriodsAsync(documentId, ct).ConfigureAwait(false)).Where(p => new PeriodKey(p).IsValid)];
    }

    /// <summary>
    /// Підсумок для опитування (живе оновлення, 30 с): та сама ОДНА команда, що й <see cref="GetSummaryAsync"/>, плюс
    /// ETag з усіх полів відповіді. <paramref name="ifNoneMatch"/> збігся — <c>Summary = null</c> (304 без тіла).
    /// </summary>
    /// <remarks>
    /// ⚠ ETag рахується з ВІДПОВІДІ (ревізії, лічильники, «непрочитано», згадка, право запису), а не лише з ревізій:
    /// «прочитано» в іншій вкладці міняє <c>unread</c> без зміни ревізії. Тому 304 економить тіло, а не запит до бази.
    /// </remarks>
    public async Task<(TableDiscussionSummaryDto? Summary, string ETag)> GetSummaryIfChangedAsync(
        long documentId, string? ifNoneMatch, CancellationToken ct)
    {
        var summary = await GetSummaryAsync(documentId, ct).ConfigureAwait(false);
        var etag = SummaryETag(summary);
        return (IsNotModified(ifNoneMatch, etag) ? null : summary, etag);
    }

    /// <summary>Ключ рядка підсумку: «КОД» (оригінал) або «КОД#sheetCopyId» (копія) — як <c>sheetStates</c> у <c>GET …/tables</c>.</summary>
    internal static string SummaryKey(string tableCode, long sheetCopyKey)
        => sheetCopyKey == 0 ? tableCode : tableCode + "#" + sheetCopyKey.ToString(CultureInfo.InvariantCulture);

    /// <summary>ETag підсумку: короткий хеш усіх полів відповіді в стабільному порядку.</summary>
    internal static string SummaryETag(TableDiscussionSummaryDto summary)
    {
        var text = new System.Text.StringBuilder(summary.CanWrite ? "w" : "-");
        foreach (var item in summary.Items)
        {
            text.Append('|').Append(item.Key)
                .Append(':').Append(item.Revision.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(item.Total.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(item.Unread.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(item.LastMessageId.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(item.MentionedMe ? '1' : '0');
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        return "\"ds-" + Convert.ToHexString(hash, 0, 12) + "\"";
    }

    /// <summary>
    /// Сторінка повідомлень чату таблиці. <paramref name="ifNoneMatch"/> збігся з ревізією — <c>Page = null</c> (304).
    /// </summary>
    public async Task<(TableDiscussionPageDto? Page, string ETag)> ListMessagesAsync(
        long documentId, string tableCode, long? before, long? after, int? limit, int? periodKey,
        string? ifNoneMatch, long? sheetCopyId, string? sheetCode, CancellationToken ct)
    {
        var chat = await TableDiscussionAccess
            .ResolveAsync(access, currentUser, store, sheetCopies, documentId, tableCode, sheetCopyId, sheetCode, ct).ConfigureAwait(false);

        if ((before is not null && after is not null)
            || (before is < 0) || (after is < 0)
            || (periodKey is { } p && !new PeriodKey(p).IsValid))
        {
            throw TableDiscussionAccess.BodyInvalid("Недійсні межі сторінки чату.");
        }

        // The numbers of a chat seen in a part of its periods are those of that part, here and in the summary.
        var state = await (chat.AllowedPeriods is { } months
            ? store.StateOfPeriodsAsync(documentId, chat.Key, chat.SheetCopyKey, months, ct)
            : store.GetStateAsync(documentId, chat.Key, chat.SheetCopyKey, ct)).ConfigureAwait(false);
        var lastRead = await store.GetLastReadAsync(chat.UserId, documentId, chat.Key, chat.SheetCopyKey, ct).ConfigureAwait(false);
        var canWrite = await TableDiscussionAccess.CanDiscussAsync(access, chat.Profile, documentId, ct).ConfigureAwait(false);
        var canModerate = await TableDiscussionAccess.CanModerateAsync(access, chat.Profile, documentId, ct).ConfigureAwait(false);

        // Заархівований проєкт: чат лише для читання (запис, правка, видалення, модерація вимкнені).
        if (await TableDiscussionAccess.IsReadOnlyAsync(candidateSource, documentId, ct).ConfigureAwait(false))
        {
            canWrite = false;
            canModerate = false;
        }

        var size = TableDiscussionRules.PageSize(limit);
        var etag = string.Create(
            CultureInfo.InvariantCulture,
            $"\"tc-{state.Revision}-{lastRead}-{(canWrite ? 'w' : '-')}{(canModerate ? 'm' : '-')}-{before}-{after}-{size}-{periodKey}-{chat.SheetCopyKey}-{chat.Key.StateCode}{PartOf(chat.AllowedPeriods)}\"");

        if (IsNotModified(ifNoneMatch, etag))
        {
            return (null, etag);
        }

        var rows = await store
            .ListAsync(documentId, chat.Key, chat.SheetCopyKey, before, after, periodKey, chat.AllowedPeriods,
                after is null ? size + 1 : size, ct)
            .ConfigureAwait(false);

        var hasMore = false;
        if (after is null)
        {
            hasMore = rows.Count > size;
            rows = [.. rows.Take(size).Reverse()];
        }

        var messages = await MapAsync(rows, chat.UserId, canWrite, canModerate, ct).ConfigureAwait(false);

        return (new TableDiscussionPageDto(
            messages, hasMore, state.Revision, state.LastMessageId, lastRead, canWrite, canModerate), etag);
    }

    /// <summary>The periods in the ETag: with others the page is another one, even when the numbers are equal by chance.</summary>
    private static string PartOf(IReadOnlyCollection<int>? periods)
        => periods is null
            ? string.Empty
            : "-" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join(',', periods.Order()))), 0, 8);

    /// <summary>Кандидати у згадки: лише користувачі, які бачать таблицю (в періоді, якщо заданий).</summary>
    public async Task<TableDiscussionMentionCandidatesDto> MentionCandidatesAsync(
        long documentId, string tableCode, string? q, int? periodKey, long? sheetCopyId, string? sheetCode, CancellationToken ct)
    {
        var chat = await TableDiscussionAccess
            .ResolveAsync(access, currentUser, store, sheetCopies, documentId, tableCode, sheetCopyId, sheetCode, ct).ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleAsync(access, chat.Profile, documentId, "Document.Discuss", ct).ConfigureAwait(false);

        var query = q?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length < 2)
        {
            return new TableDiscussionMentionCandidatesDto([]);
        }

        if (periodKey is { } pk && (!new PeriodKey(pk).IsValid || !chat.CanSeePeriod(pk)))
        {
            return new TableDiscussionMentionCandidatesDto([]);
        }

        PeriodKey? period = periodKey is { } v ? new PeriodKey(v) : null;
        var result = new List<TableDiscussionMentionCandidateDto>();

        // Страничний перебір: кандидатів без доступу відсіює CanSee, тож береться більше, ніж потрібно.
        // P-7 (рішення PO 11.11, варіант А): доступ перевіряється лише для MentionScanBudget найближчих збігів.
        var whole = false;
        for (var skip = 0; skip < MentionScanBudget && result.Count < MaxMentions; skip += 40)
        {
            var page = await candidateSource.SearchCandidatesAsync(query, skip, 40, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                whole = true;
                break;
            }

            foreach (var candidate in page)
            {
                if (candidate.Id == chat.UserId)
                {
                    continue;
                }

                if (result.Count >= MaxMentions)
                {
                    return new TableDiscussionMentionCandidatesDto(result, Common.ListPart.Open(result.Count, more: true));
                }

                if (await TableDiscussionAccess
                        .CanSeeAsync(access, candidate.Id, documentId, tableCode, chat.SheetCode, period, ct).ConfigureAwait(false))
                {
                    result.Add(new TableDiscussionMentionCandidateDto(candidate.Id, candidate.DisplayName));
                }
            }

            if (page.Count < 40)
            {
                whole = true;
                break;
            }
        }

        // The last page read may be full and yet the last one: one row more answers it, without an access decision.
        whole = whole || (await candidateSource.SearchCandidatesAsync(query, MentionScanBudget, 1, ct).ConfigureAwait(false)).Count == 0;
        return new TableDiscussionMentionCandidatesDto(result, Common.ListPart.Open(result.Count, more: !whole));
    }

    /// <summary>Непрочитані згадки поточного користувача в таблицях і періодах, які він досі бачить.</summary>
    public async Task<TableDiscussionMentionTasksDto> MyMentionsAsync(int? limit, CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new Errors.AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        var size = TableDiscussionRules.PageSize(limit);
        var scopes = new Dictionary<long, DocumentReadScope?>();
        var items = new List<TableDiscussionMentionTaskDto>();
        long? before = null;
        for (var read = 0; read < MyMentionsBudget;)
        {
            var take = before is null ? size * 3 : NextMentions;
            var rows = await store.MyMentionsAsync(userId, before, take, ct).ConfigureAwait(false);
            await AddScopesAsync(profile, rows, scopes, ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                var scope = scopes[row.DocumentId];
                var period = new PeriodKey(row.PeriodKey);
                // ✎ Порція 6: аркуш — з повідомлення; без нього (до міграції) — лише однозначний код, а неоднозначний закрито.
                var sheets = scope?.SheetCodesOfTableCode(row.TableCode) ?? [];
                var sheet = sheets.Count > 1 ? row.SheetCode : sheets.Count == 1 ? sheets[0] : null;
                if (scope is null || sheet is null || !period.IsValid || !scope.CanReadTableCodeIn(row.TableCode, sheet, period))
                {
                    continue;
                }

                if (items.Count == size)
                {
                    return await TasksAsync(items, more: true, ct).ConfigureAwait(false);
                }

                items.Add(new TableDiscussionMentionTaskDto(
                    row.MessageId, row.DocumentId, row.TableCode, row.PeriodKey, row.AuthorUserId, row.AuthorName,
                    Snippet(row.Body), Utc(row.CreatedAt), row.SheetCopyKey == 0 ? null : row.SheetCopyKey, sheet));
            }

            if (rows.Count < take)
            {
                return await TasksAsync(items, more: false, ct).ConfigureAwait(false);
            }

            read += rows.Count;
            before = rows[^1].MessageId;
        }

        // The last one looked through may be the last of all: one row more answers it.
        var more = (await store.MyMentionsAsync(userId, before, 1, ct).ConfigureAwait(false)).Count > 0;
        return await TasksAsync(items, more, ct).ConfigureAwait(false);
    }

    private async Task<TableDiscussionMentionTasksDto> TasksAsync(List<TableDiscussionMentionTaskDto> items, bool more, CancellationToken ct)
    {
        var kinds = await PeriodKindNames.OfAsync(periods, items.Select(i => i.DocumentId), ct).ConfigureAwait(false);
        return new TableDiscussionMentionTasksDto(
            [.. items.Select(i => i with { PeriodKind = kinds.GetValueOrDefault(i.DocumentId) })], Common.ListPart.Open(items.Count, more));
    }

    /// <summary>What the person may read in the documents of <paramref name="rows"/> not asked yet: one batch for all of them.</summary>
    private async Task AddScopesAsync(
        AccessProfile profile, IReadOnlyList<TableDiscussionMentionRow> rows, Dictionary<long, DocumentReadScope?> scopes, CancellationToken ct)
    {
        List<long> asked = [.. rows.Select(r => r.DocumentId).Where(id => !scopes.ContainsKey(id)).Distinct()];
        if (asked.Count == 0)
        {
            return;
        }

        var visible = await access.CanReadDocumentsAsync(profile, asked, ct).ConfigureAwait(false);
        List<long> readable = [.. asked.Where(id => visible.TryGetValue(id, out var read) && read.IsAllowed)];
        var found = await access.ReadScopesAsync(profile, readable, ct).ConfigureAwait(false);
        foreach (var id in asked)
        {
            scopes[id] = found.GetValueOrDefault(id);
        }
    }

    // ── спільне ─────────────────────────────────────────────────────────────────────

    /// <summary>Будує DTO повідомлень: імена згаданих, права читача на кожне.</summary>
    internal async Task<IReadOnlyList<TableDiscussionMessageDto>> MapAsync(
        IReadOnlyList<TableDiscussionMessageRow> rows, int viewerId, bool canWrite, bool canModerate, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var mentions = await store.MentionsAsync([.. rows.Select(r => r.Id)], ct).ConfigureAwait(false);
        var names = await store
            .UserNamesAsync([.. mentions.Values.SelectMany(v => v).Distinct()], ct).ConfigureAwait(false);

        return [.. rows.Select(r => Map(r, viewerId, canWrite, canModerate, clock.UtcNow, mentions, names))];
    }

    internal static TableDiscussionMessageDto Map(
        TableDiscussionMessageRow row, int viewerId, bool canWrite, bool canModerate, DateTime now,
        IReadOnlyDictionary<long, IReadOnlyList<int>> mentions, IReadOnlyDictionary<int, string> names)
    {
        var deleted = row.DeletedAt is not null;
        var editableUntil = row.CreatedAt + TableDiscussionMessage.EditWindow;
        var canEdit = canWrite && !deleted && row.AuthorUserId == viewerId && now <= editableUntil;

        var mentioned = deleted || !mentions.TryGetValue(row.Id, out var ids)
            ? []
            : ids.Where(names.ContainsKey).Select(u => new TableDiscussionMentionDto(u, names[u])).ToList();

        return new TableDiscussionMessageDto(
            row.Id, row.TableCode, row.PeriodKey, row.AuthorUserId, row.AuthorName,
            deleted ? null : row.Body, deleted, Utc(row.CreatedAt), Utc(row.EditedAt), Utc(row.DeletedAt),
            canEdit, canEdit ? Utc(editableUntil) : null,
            !deleted && ((canWrite && row.AuthorUserId == viewerId) || canModerate), mentioned);
    }

    internal static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    internal static DateTime? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    private static string Snippet(string body)
    {
        var flat = body.Replace('\n', ' ').Replace('\t', ' ');
        return flat.Length <= 160 ? flat : flat[..160];
    }

    /// <summary>Чи збігся <c>If-None-Match</c> з ETag (список, слабка форма, <c>*</c>).</summary>
    internal static bool IsNotModified(string? header, string etag)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        foreach (var raw in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
            if (candidate == "*" || string.Equals(candidate, etag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
