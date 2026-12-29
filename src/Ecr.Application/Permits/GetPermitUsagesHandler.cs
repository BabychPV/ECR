// src/Ecr.Application/Permits/GetPermitUsagesHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits;

/// <summary>
/// «Де використано» дозвіл (<c>GET /permits/{id}/usages</c>): документи, період, аркуш-таблиця-рядок або поле шапки,
/// де дозвіл стоїть значенням.
/// </summary>
/// <remarks>
/// <para>
/// Права - як у читання дозволу (<c>Registry.View</c> + грант <c>Read</c> на реєстр шапки типу; заборона - той самий
/// <c>404</c>). Додатково відповідь звужена проєктами, документи яких читач бачить (<c>Document.View</c> у проєкті):
/// чужі документи не рахуються й не називаються, інакше картка дозволу розкривала б існування документів.
/// </para>
/// <para>
/// ⚠ Прихований реєстр шапки типу дозволу (FEATURE-PERMITS R4) тут НЕ виключається - це відповідь на питання «де
/// обрано саме цей дозвіл», а не перелік довідників.
/// </para>
/// </remarks>
public sealed class GetPermitUsagesHandler(
    IPermitTypeStore permitTypes,
    IRegistryStore registries,
    IPermitStore permits,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на читання довідників (дозволів).</summary>
    public const string Permission = "Registry.View";

    /// <summary>Право на перегляд документів проєкту: без нього документ у відповідь не потрапляє.</summary>
    public const string DocumentPermission = "Document.View";

    /// <summary>Розмір переліку за замовчуванням.</summary>
    public const int DefaultLimit = 200;

    /// <summary>Найбільший розмір переліку.</summary>
    public const int MaxLimit = 500;

    /// <summary>Читає використання.</summary>
    /// <param name="permitId">Дозвіл (запис шапки).</param>
    /// <param name="periodKey">Лише цей період; <c>null</c> - усі.</param>
    /// <param name="limit">Розмір переліку 1..500; <c>null</c> - 200. Лічильники рахують усе.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-PRM-0404</c>.</exception>
    /// <exception cref="BusinessRuleException">Період чи ліміт поза межами - <c>ECR-REQ-0422</c>.</exception>
    public async Task<PermitUsageDto> HandleAsync(long permitId, int? periodKey, int? limit, CancellationToken ct)
    {
        await new PermitLocator(permitTypes, registries, access, currentUser)
            .FindAsync(permitId, Permission, GrantLevel.Read, ct).ConfigureAwait(false);

        if (periodKey is { } key && !new PeriodKey(key).IsValid)
        {
            throw Invalid("err.ECR-REQ-0422.malformedRequest", "Період задано хибно (очікується YYYYNN).");
        }

        if (limit is { } l && l is < 1 or > MaxLimit)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Розмір переліку поза межами 1..{MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var profile = await access.BuildProfileAsync(currentUser.UserId!.Value, ct).ConfigureAwait(false);
        var projects = ListDocumentsHandler.ReadableProjects(profile, DocumentPermission);
        if (projects.Count == 0)
        {
            return new PermitUsageDto(permitId, 0, 0, false, []);
        }

        var take = limit ?? DefaultLimit;
        var page = await permits.FindUsagesAsync(
            permitId, projects, periodKey, take, ct, withPlaces: DocumentSheetVisibility.HasRestrictions(profile)).ConfigureAwait(false);
        if (page.AllPlaces is not { } all)
        {
            return await WithoutHiddenCellsAsync(profile, page, known: null, ct).ConfigureAwait(false);
        }

        // F300: the list is cut among the places this reader sees. Cut before that, it could be empty while the numbers above it are not.
        var (seen, scopes) = await PermitDocumentCounts.SeenAsync(access, profile, all, ct).ConfigureAwait(false);
        IReadOnlyList<PermitUsageItemDto> items = [];
        if (seen.Count > 0)
        {
            var shown = await permits.FindUsagesAsync(
                permitId, projects, periodKey, take, ct, only: PermitDocumentCounts.First(seen, take)).ConfigureAwait(false);
            items = (await WithoutHiddenCellsAsync(profile, shown, scopes, ct).ConfigureAwait(false)).Items;
        }

        var history = seen.FindAll(p => p.IsHistory);
        var links = PermitDocumentCounts.UsesOf(seen.Where(p => !p.IsHistory));
        var historyLinks = PermitDocumentCounts.UsesOf(history);
        return page.Usage with
        {
            DocumentCount = seen.Select(p => p.DocumentId).Distinct().Count(),
            HistoryDocumentCount = history.Select(p => p.DocumentId).Distinct().Count(),
            LinkCount = links,
            HistoryLinkCount = historyLinks,
            Truncated = links + historyLinks > items.Count,
            Items = items,
        };
    }

    /// <summary>
    /// ⛔ S-4: місце комірки поза межами читання документа (Deny, D-214, період) не називається — те саме рішення, що й зріз.
    /// Поля шапки лишаються: шапку бачить кожен, хто бачить документ.
    /// ⛔ B128c: запис історії рядка (<c>history</c> з таблицею) — те саме правило, що й комірка: колонка в межах читання хоч
    /// в одному з періодів, які дає сховище (<see cref="PermitUsagePage.ItemPeriods"/>): частина місяця — її місяць; сегмент
    /// рядка — періоди, де рядок живий І сегмент чинний (з фільтром — лише період фільтра). Без таких періодів запис не
    /// називається. Запис історії поля шапки лишається, як шапка.
    /// ⚠ F13: НЕ місяць <c>ValidFrom</c> — він і пропускав запис рядка, живого лише в недоступному періоді, і ховав сегмент,
    /// чинний і в доступному.
    /// ⛔ B136: запис історії рядка несе <see cref="PermitUsageItemDto.LinkPeriodKey"/> — найраніший з цих періодів, де колонку
    /// видно цьому читачу (ті самі дані сторінки, без нових запитів).
    /// F327: the column is asked for by its id, as on the page of the document. By code only the version of today is known, and a month before
    /// a move that renamed the column has the old code: its places were left out.
    /// F300: the numbers are those of the places that stay, as in the list of permits.
    /// </summary>
    private async Task<PermitUsageDto> WithoutHiddenCellsAsync(
        Security.AccessProfile profile, PermitUsagePage page, IReadOnlyDictionary<long, Security.DocumentReadScope>? known, CancellationToken ct)
    {
        var usage = page.Usage;

        // The limits of all documents of the page are asked for at once, unless the caller has them.
        var scopes = known ?? await access.ReadScopesAsync(
            profile, [.. usage.Items.Where(i => i.TableCode is not null).Select(i => i.DocumentId).Distinct()], ct).ConfigureAwait(false);
        var kept = new List<PermitUsageItemDto>(usage.Items.Count);
        var removedHistory = 0;
        var rule = new PermitPlaceVisibility(page.MonthColumns);

        for (var i = 0; i < usage.Items.Count; i++)
        {
            var item = usage.Items[i];
            var isCell = string.Equals(item.Kind, PermitUsageKinds.Cell, StringComparison.Ordinal);
            var isRowHistory = string.Equals(item.Kind, PermitUsageKinds.History, StringComparison.Ordinal) && item.TableCode is not null;
            if (!isCell && !isRowHistory)
            {
                kept.Add(item);
                continue;
            }

            var periods = page.ItemPeriods[i] ?? [];
            var readable = item.TableCode is { } table && scopes.TryGetValue(item.DocumentId, out var scope)
                ? periods.Where(p => rule.Sees(scope, item.DocumentId, p, page.ItemColumns[i], table, item.FieldCode)).ToList()
                : [];
            if (readable.Count > 0)
            {
                // ⛔ B136: посилання запису історії рядка — на найраніший ВИДИМИЙ читачу період, а не місяць validFrom.
                kept.Add(isRowHistory ? item with { LinkPeriodKey = readable.Min() } : item);
            }
            else if (isRowHistory)
            {
                removedHistory++;
            }
        }

        var removed = usage.Items.Count - kept.Count;
        var (documents, withHistory) = (usage.DocumentCount, usage.HistoryDocumentCount);
        if (removed > 0)
        {
            documents = kept.Select(i => i.DocumentId).Distinct().Count();
            withHistory = kept.Where(i => string.Equals(i.Kind, PermitUsageKinds.History, StringComparison.Ordinal))
                .Select(i => i.DocumentId).Distinct().Count();
        }

        // ⚠ Items = kept завжди: навіть без схованих записи історії рядка отримали LinkPeriodKey (B136).
        return usage with
        {
            DocumentCount = documents,
            HistoryDocumentCount = withHistory,
            LinkCount = usage.LinkCount - (removed - removedHistory),
            HistoryLinkCount = usage.HistoryLinkCount - removedHistory,
            Items = kept,
        };
    }

    private static BusinessRuleException Invalid(string messageKey, string message)
        => new(ErrorCodes.RequestInvalid, message, new Dictionary<string, object?> { ["messageKey"] = messageKey });
}
