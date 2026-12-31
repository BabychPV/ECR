// src/Ecr.Application/Documents/Discussions/TableDiscussionCommands.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Discussions;

/// <summary>Запис у чат таблиці: нове повідомлення, правка, м'яке видалення, «прочитано».</summary>
/// <remarks>
/// ⛔ Пише лише в <c>doc.TableDiscussion*</c> і журнал безпеки. Комірки, розрахунки, стани аркушів і перерахунок не
/// торкаються. Дозволено в будь-якому стані документа й закритому періоді (коментар — не дані), КРІМ заархівованого
/// проєкту — там чат лише для читання. Зведення чату (<c>Revision</c>, лічильник) оновлюється в ТІЙ САМІЙ транзакції,
/// що й повідомлення.
/// </remarks>
public sealed class TableDiscussionCommands(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    ITableDiscussionStore store,
    IDocumentSheetCopyStore sheetCopies,
    IEditAssignmentManagementStore documents,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    TableDiscussionQueries queries)
{
    /// <summary>Тип події журналу: повідомлення написано.</summary>
    public const string PostedEvent = "TableDiscussionMessagePosted";

    /// <summary>Тип події журналу: повідомлення відредаговано.</summary>
    public const string EditedEvent = "TableDiscussionMessageEdited";

    /// <summary>Тип події журналу: повідомлення видалено (текст зберігається тут).</summary>
    public const string DeletedEvent = "TableDiscussionMessageDeleted";

    /// <summary>
    /// Пише повідомлення. <c>Created = false</c> — повтор із тим самим <c>clientMessageId</c>: повернуто ІСНУЮЧЕ
    /// повідомлення, друге не створювалося, зведення не змінювалось.
    /// </summary>
    public async Task<(TableDiscussionMessageDto Message, bool Created)> PostAsync(
        long documentId, string tableCode, PostTableDiscussionMessageRequest request, long? sheetCopyId, string? sheetCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var chat = await TableDiscussionAccess
            .ResolveAsync(access, currentUser, store, sheetCopies, documentId, tableCode, sheetCopyId, sheetCode, ct).ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleAsync(access, chat.Profile, documentId, "Document.Discuss", ct).ConfigureAwait(false);

        if (await TableDiscussionAccess.IsReadOnlyAsync(documents, documentId, ct).ConfigureAwait(false))
        {
            throw TableDiscussionAccess.ProjectArchived(documentId);
        }

        var body = TableDiscussionRules.Normalize(request.Body);
        if (body is null || !new PeriodKey(request.PeriodKey).IsValid
            || (request.MentionUserIds?.Count ?? 0) > TableDiscussionAccess.MaxMentions)
        {
            throw TableDiscussionAccess.BodyInvalid("Текст повідомлення, період або згадки недійсні.");
        }

        if (!chat.CanSeePeriod(request.PeriodKey))
        {
            throw TableDiscussionAccess.Forbidden(
                "err.ECR-ACCS-0403.discussionPeriodForbidden", "Your access does not cover this period.");
        }

        Guid? clientId = request.ClientMessageId is { } given && given != Guid.Empty ? given : null;
        if (clientId is { } known)
        {
            var existing = await store
                .FindByClientIdAsync(documentId, chat.Key, chat.SheetCopyKey, chat.UserId, known, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                return (await MapRowAsync(existing, chat, documentId, ct).ConfigureAwait(false), false);
            }
        }

        var mentions = await TableDiscussionAccess
            .FilterMentionsAsync(access, documentId, tableCode, chat.SheetCode, request.PeriodKey, request.MentionUserIds, chat.UserId, ct)
            .ConfigureAwait(false);

        var now = clock.UtcNow;
        var message = new TableDiscussionMessage(
            documentId, tableCode, request.PeriodKey, chat.UserId, body, now, clientId, chat.SheetCopyKey, chat.SheetCode);
        TableDiscussionMessageRow? duplicate = null;

        try
        {
            await uow.WriteDocumentAsync(access, chat.Profile, documentId, async innerCt =>
            {
                // Блокування зведення серіалізує паралельні повтори: другий побачить уже збережене й нічого не пише.
                var state = await store.LockStateAsync(documentId, chat.Key, chat.SheetCopyKey, innerCt).ConfigureAwait(false);

                if (clientId is { } id)
                {
                    duplicate = await store
                        .FindByClientIdAsync(documentId, chat.Key, chat.SheetCopyKey, chat.UserId, id, innerCt).ConfigureAwait(false);
                    if (duplicate is not null)
                    {
                        return;
                    }
                }

                store.Add(message);
                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false); // ідентифікатор — з бази

                state.OnPosted(message.Id, now);
                await store.ReplaceMentionsAsync(message, mentions, innerCt).ConfigureAwait(false);

                await audit.WriteSecurityEventAsync(
                    new SecurityEventRecord(
                        now, PostedEvent, null, null,
                        JsonSerializer.Serialize(new
                        {
                            documentId, tableCode, sheetCode = chat.SheetCode, sheetCopyId = chat.SheetCopyKey, messageId = message.Id, periodKey = request.PeriodKey,
                            length = body.Length, mentions,
                        }),
                        chat.UserId, currentUser.CorrelationId),
                    innerCt).ConfigureAwait(false);

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (clientId is not null && EditAssignments.EditAssignmentAccess.IsUniqueViolation(ex))
        {
            // Паралельний дублікат проскочив повз перевірку: транзакцію відкотило, віддаємо те, що збереглось.
            duplicate = await store
                .FindByClientIdAsync(documentId, chat.Key, chat.SheetCopyKey, chat.UserId, clientId.Value, ct).ConfigureAwait(false);
            if (duplicate is null)
            {
                throw;
            }
        }
        catch (Exception ex) when (TableDiscussionAccess.IsForeignKeyViolation(ex))
        {
            // Документ видалили між перевіркою доступу й записом: чистий 404, не 500.
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        return duplicate is not null
            ? (await MapRowAsync(duplicate, chat, documentId, ct).ConfigureAwait(false), false)
            : (await MapOneAsync(message, chat, ct).ConfigureAwait(false), true);
    }

    /// <summary>Правка свого повідомлення в межах вікна.</summary>
    public async Task<TableDiscussionMessageDto> EditAsync(
        long documentId, string tableCode, long messageId, EditTableDiscussionMessageRequest request, long? sheetCopyId, string? sheetCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var chat = await TableDiscussionAccess
            .ResolveAsync(access, currentUser, store, sheetCopies, documentId, tableCode, sheetCopyId, sheetCode, ct).ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleAsync(access, chat.Profile, documentId, "Document.Discuss", ct).ConfigureAwait(false);

        if (await TableDiscussionAccess.IsReadOnlyAsync(documents, documentId, ct).ConfigureAwait(false))
        {
            throw TableDiscussionAccess.ProjectArchived(documentId);
        }

        var now = clock.UtcNow;
        TableDiscussionMessage? edited = null;

        await uow.WriteDocumentAsync(access, chat.Profile, documentId, async innerCt =>
        {
            var message = await store.FindMessageForUpdateAsync(documentId, chat.Key, chat.SheetCopyKey, messageId, innerCt).ConfigureAwait(false);
            if (message is null || !chat.CanSeePeriod(message.PeriodKey))
            {
                throw TableDiscussionAccess.MessageNotFound(documentId);
            }

            if (message.IsDeleted)
            {
                throw Rule("err.ECR-REQ-0422.discussionMessageDeleted", "The message was deleted.");
            }

            if (message.AuthorUserId != chat.UserId)
            {
                throw TableDiscussionAccess.Forbidden(
                    "err.ECR-ACCS-0403.discussionEditForbidden", "Only the author can edit a message.");
            }

            if (!message.IsWithinEditWindow(now))
            {
                throw Rule(
                    "err.ECR-REQ-0422.discussionEditWindowClosed", "The edit window is closed.",
                    new Dictionary<string, object?>
                    {
                        ["minutes"] = ((int)TableDiscussionMessage.EditWindow.TotalMinutes)
                            .ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }

            var body = TableDiscussionRules.Normalize(request.Body);
            if (body is null || (request.MentionUserIds?.Count ?? 0) > TableDiscussionAccess.MaxMentions)
            {
                throw TableDiscussionAccess.BodyInvalid("Текст повідомлення або згадки недійсні.");
            }

            var state = await store.LockStateAsync(documentId, chat.Key, chat.SheetCopyKey, innerCt).ConfigureAwait(false);
            var oldBody = message.Body;
            message.Edit(body, now);
            state.OnEdited();

            IReadOnlyList<int>? mentions = null;
            if (request.MentionUserIds is not null)
            {
                mentions = await TableDiscussionAccess
                    .FilterMentionsAsync(access, documentId, tableCode, chat.SheetCode, message.PeriodKey, request.MentionUserIds, chat.UserId, innerCt)
                    .ConfigureAwait(false);
                await store.ReplaceMentionsAsync(message, mentions, innerCt).ConfigureAwait(false);
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, EditedEvent, null, null,
                    JsonSerializer.Serialize(new { documentId, tableCode, sheetCode = chat.SheetCode, sheetCopyId = chat.SheetCopyKey, messageId, oldBody, newBody = body, mentions }),
                    chat.UserId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            edited = message;
        }, ct).ConfigureAwait(false);

        return await MapOneAsync(edited!, chat, ct).ConfigureAwait(false);
    }

    /// <summary>М'яке видалення (автор або модератор); повторне — без змін.</summary>
    public async Task DeleteAsync(
        long documentId, string tableCode, long messageId, long? sheetCopyId, string? sheetCode, CancellationToken ct)
    {
        var chat = await TableDiscussionAccess
            .ResolveAsync(access, currentUser, store, sheetCopies, documentId, tableCode, sheetCopyId, sheetCode, ct).ConfigureAwait(false);

        if (await TableDiscussionAccess.IsReadOnlyAsync(documents, documentId, ct).ConfigureAwait(false))
        {
            throw TableDiscussionAccess.ProjectArchived(documentId);
        }

        var moderator = await TableDiscussionAccess
            .CanModerateAsync(access, chat.Profile, documentId, ct).ConfigureAwait(false);
        var author = await TableDiscussionAccess
            .CanDiscussAsync(access, chat.Profile, documentId, ct).ConfigureAwait(false);

        var now = clock.UtcNow;

        await uow.WriteDocumentAsync(access, chat.Profile, documentId, async innerCt =>
        {
            var message = await store.FindMessageForUpdateAsync(documentId, chat.Key, chat.SheetCopyKey, messageId, innerCt).ConfigureAwait(false);
            if (message is null || !chat.CanSeePeriod(message.PeriodKey))
            {
                throw TableDiscussionAccess.MessageNotFound(documentId);
            }

            if (message.IsDeleted)
            {
                return;
            }

            var own = message.AuthorUserId == chat.UserId && author;
            if (!own && !moderator)
            {
                throw TableDiscussionAccess.Forbidden(
                    "err.ECR-ACCS-0403.discussionDeleteForbidden", "Only the author or a moderator can delete.");
            }

            var state = await store.LockStateAsync(documentId, chat.Key, chat.SheetCopyKey, innerCt).ConfigureAwait(false);
            message.SoftDelete(chat.UserId, now);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            await store.RemoveMentionsAsync(messageId, innerCt).ConfigureAwait(false);
            state.OnDeleted(await store.LastLiveAtAsync(documentId, chat.Key, chat.SheetCopyKey, innerCt).ConfigureAwait(false));

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, DeletedEvent, message.AuthorUserId, null,
                    JsonSerializer.Serialize(new
                    {
                        documentId, tableCode, sheetCode = chat.SheetCode, sheetCopyId = chat.SheetCopyKey, messageId, periodKey = message.PeriodKey, body = message.Body,
                        byModerator = !own,
                    }),
                    chat.UserId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Позначка «прочитано до» (монотонна). Поріг зрізається до найбільшого id, ВИДИМОГО читачеві (у його періодах):
    /// інакше роль, звужена періодами, «прочитала» б повідомлення, яких не бачить, і розкрила б їх існування.
    /// </summary>
    public async Task MarkReadAsync(
        long documentId, string tableCode, MarkTableDiscussionReadRequest request, long? sheetCopyId, string? sheetCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var chat = await TableDiscussionAccess
            .ResolveAsync(access, currentUser, store, sheetCopies, documentId, tableCode, sheetCopyId, sheetCode, ct).ConfigureAwait(false);

        if (request.LastReadMessageId < 0)
        {
            throw TableDiscussionAccess.BodyInvalid("Недійсна позначка «прочитано».");
        }

        var visibleMax = await store
            .MaxVisibleIdAsync(documentId, chat.Key, chat.SheetCopyKey, chat.AllowedPeriods, ct).ConfigureAwait(false);
        var upTo = Math.Min(request.LastReadMessageId, visibleMax);
        if (upTo == 0)
        {
            return;
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await store.MarkReadAsync(chat.UserId, documentId, chat.Key, chat.SheetCopyKey, upTo, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<TableDiscussionMessageDto> MapOneAsync(
        TableDiscussionMessage message, TableChatAccess chat, CancellationToken ct)
    {
        var names = await store.UserNamesAsync([message.AuthorUserId], ct).ConfigureAwait(false);
        var row = new TableDiscussionMessageRow(
            message.Id, message.TableDefCode, message.PeriodKey, message.AuthorUserId,
            names.GetValueOrDefault(message.AuthorUserId, string.Empty), message.Body,
            message.CreatedAt, message.EditedAt, message.DeletedAt);

        return await MapRowAsync(row, chat, message.DocumentId, ct).ConfigureAwait(false);
    }

    private async Task<TableDiscussionMessageDto> MapRowAsync(
        TableDiscussionMessageRow row, TableChatAccess chat, long documentId, CancellationToken ct)
    {
        // Сюди доходять лише після перевірки Document.Discuss і «не архів» — тож писати можна.
        var canModerate = await TableDiscussionAccess
            .CanModerateAsync(access, chat.Profile, documentId, ct).ConfigureAwait(false);

        return (await queries.MapAsync([row], chat.UserId, canWrite: true, canModerate, ct).ConfigureAwait(false))[0];
    }

    private static Errors.BusinessRuleException Rule(
        string messageKey, string message, IReadOnlyDictionary<string, object?>? extra = null)
        => EditAssignments.EditAssignmentAccess.Invalid(messageKey, message, extra);
}
