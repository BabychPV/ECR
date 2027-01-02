// src/Ecr.Application/Periods/ProjectDocumentReopenHandlers.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Periods;

/// <summary>Діючі винятки «місяць відкрито для документа» в проєкті — для вкладки Periods.</summary>
/// <param name="CanClose">Чи може поточний користувач закрити виняток («Close now»): право <c>Period.Reopen</c> у проєкті.</param>
/// <param name="Items">Винятки ВИДИМИХ користувачеві документів, за місяцем і номером документа.</param>
public sealed record ProjectDocumentReopens(bool CanClose, IReadOnlyList<ProjectDocumentReopenItem> Items);

/// <summary>
/// Перелік діючих винятків проєкту (приймальна i4: «January shows "Locked · 1 document reopened until …" with the
/// document name and a "Close now" action»).
/// </summary>
/// <remarks>
/// ⛔ Невидимий проєкт — <c>404</c>, як і відсутній (<see cref="ProjectVisibility"/>). Документ, якого користувач не
/// бачить, у перелік НЕ потрапляє: ні номера, ні строку — інакше рядок Periods розповідав би про схований документ.
/// Окремого права на читання немає: банер на сторінці документа теж бачить кожен, хто бачить документ.
/// </remarks>
public sealed class ListProjectDocumentReopensHandler(
    IDocumentPeriodReopenStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IDocumentStore? documents = null)    // `null` - tests.
{
    /// <summary>Діючі винятки проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ProjectDocumentReopens> HandleAsync(int projectId, CancellationToken ct)
    {
        var profile = await OpenDocumentPeriodReopenHandler.ProfileAsync(access, currentUser, ct).ConfigureAwait(false);

        // ✎ P-1129-ACCESS (3c): рядки нижче фільтруються по документу; у режимі власника проєкт відомий і власникові, і виконавцеві.
        await ProjectVisibility.RequireKnownAsync(access, profile, projectId, ct).ConfigureAwait(false);

        var rows = await store.ListActiveForProjectAsync(projectId, clock.UtcNow, ct).ConfigureAwait(false);

        var visible = new List<ProjectDocumentReopenItem>(rows.Count);
        var decided = new Dictionary<long, bool>();
        foreach (var row in rows)
        {
            if (!decided.TryGetValue(row.DocumentId, out var allowed))
            {
                allowed = (await access.CanReadDocumentAsync(profile, row.DocumentId, ct).ConfigureAwait(false)).IsAllowed;
                decided[row.DocumentId] = allowed;
            }

            if (allowed)
            {
                visible.Add(row);
            }
        }

        if (visible.Count > 0 && DocumentSheetVisibility.HasRestrictions(profile))
        {
            // Which month is opened, until when and why: only of months the reader sees something of. One read for all documents.
            // The sheets are those each document has: a month opened for a sheet it was made without shows nothing.
            List<long> ids = [.. visible.Select(r => r.DocumentId).Distinct()];
            var scopes = await access.ReadScopesAsync(profile, ids, ct).ConfigureAwait(false);
            var sheets = documents is null ? null : await documents.GetIncludedSheetIdsOfDocumentsAsync(ids, ct).ConfigureAwait(false);
            IReadOnlyCollection<int>? SheetsOf(long id)
                => sheets is not null && sheets.TryGetValue(id, out var included) && included.Count > 0 ? included : null;
            visible = [.. visible.Where(r => scopes.TryGetValue(r.DocumentId, out var scope) && Documents.NamedMonths.MonthOfSheets(scope, r.PeriodKey, SheetsOf(r.DocumentId)))];
        }

        return new ProjectDocumentReopens(
            PermissionCheck.IsGrantedIn(profile, OpenDocumentPeriodReopenHandler.Permission, projectId), visible);
    }
}

/// <summary>
/// Закриває діючий виняток документа до строку («Close now», приймальна i4): місяць знову закритий і для цього документа.
/// </summary>
/// <remarks>
/// ⛔ Право — те саме, що відкриває (<c>Period.Reopen</c> у проєкті документа); невидимий документ — <c>404</c> до
/// права. Нічого відкритого — нічого не робить (<c>204</c>): повторне натискання чи гонитва з <c>PeriodStateJob</c> не
/// помилка. Журнал — той самий запис «Close», що й при заміні чи закінченні строку, причина
/// <see cref="DocumentPeriodReopen.ClosedManually"/>.
/// </remarks>
public sealed class CloseDocumentPeriodReopenHandler(
    IDocumentPeriodReopenStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,

    // ✎ D-2 (аудит 2026-11): замок рядка періоду, той самий, що бере повернення аркуша (ClosedPeriodGuard);
    // `null` — тестові фабрики без сховища процесу (без замка, як доти).
    IWorkflowStore? workflow = null)
{
    /// <summary>Закриває виняток документа за місяць.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Місяць.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task HandleAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var profile = await OpenDocumentPeriodReopenHandler.ProfileAsync(access, currentUser, ct).ConfigureAwait(false);
        var userId = profile.UserId;

        await DocumentVisibility.RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        var facts = await store.GetFactsAsync(documentId, periodKey, now, ct).ConfigureAwait(false)
                    ?? throw DocumentVisibility.NotFound(documentId);

        PermissionCheck.RequireIn(profile, OpenDocumentPeriodReopenHandler.Permission, facts.ProjectId);

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ D-2: той самий UPDLOCK на doc.Period, що бере повернення аркуша (ClosedPeriodGuard): закриття винятку
            // чекає Recall/Reopen, що вже його перевірили, а наступний бачить виняток закритим. Без рядка періоду
            // `LockPeriodAsync` кидає NotFound — закриття лишається 204-no-op, тож замок лише коли місяць є.
            if (workflow is not null && facts.PeriodState is not null)
            {
                _ = await workflow.LockPeriodAsync(documentId, new Ecr.Domain.ValueObjects.PeriodKey(periodKey), innerCt)
                    .ConfigureAwait(false);
            }

            var open = await store.FindOpenAsync(documentId, periodKey, innerCt).ConfigureAwait(false);
            if (open is null)
            {
                return;
            }

            // Прострочений, але ще не позначений задачею станів — закривається як «строк минув», від імені системи.
            var expired = !open.IsActiveAt(now);
            int? closedBy = expired ? null : userId;
            open.Close(now, closedBy, expired ? DocumentPeriodReopen.ClosedExpired : DocumentPeriodReopen.ClosedManually);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);

            await audit.WriteStructureChangeAsync(
                OpenDocumentPeriodReopenHandler.CloseRecord(
                    open, facts.TemplateVersionId, facts.BusinessKey, now, closedBy, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }
}
