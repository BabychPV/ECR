// src/Ecr.Application/Search/SearchHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Search;

/// <summary>Пошук даних для командної палітри (BE-19): документи, шаблони, довідники.</summary>
/// <remarks>
/// ⛔ Видимість — ТІ САМІ перевірки, що й у переліків: <c>Document.View</c> +
/// гранти проєкту (<c>ListDocumentsHandler.ReadableProjects</c>, ФВ-6.14 — лише проєкти з правом),
/// <c>Template.View</c>, <c>Registry.View</c>. Немає права на тип — тип просто
/// не шукається (не 403): палітра одна для всіх ролей.
/// </remarks>
public sealed class SearchHandler(ISearchStore store, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Коротший запит не шукається: одна літера збігається майже з усім.</summary>
    public const int MinTermLength = 2;

    /// <summary>Типова стеля відповіді.</summary>
    public const int DefaultLimit = 10;

    /// <summary>Абсолютна стеля відповіді, хоч би що попросив клієнт.</summary>
    public const int MaxLimit = 20;

    /// <summary>Шукає.</summary>
    /// <param name="query">Підрядок коду чи назви.</param>
    /// <param name="limit">Стеля; <c>&lt;= 0</c> — типова, понад <see cref="MaxLimit"/> — обрізається.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<IReadOnlyList<SearchHitDto>> HandleAsync(string? query, int limit, CancellationToken ct)
    {
        var term = query?.Trim() ?? string.Empty;

        // Порожньо, а не 422: палітра шле запит на кожне натискання, і перша
        // літера — це не помилка користувача.
        if (term.Length < MinTermLength)
        {
            return [];
        }

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Потрібна автентифікація.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // ✎ D-444 (AN-131, п.3): документ, відкритий наданням учасника, шукається так само, як він є в переліку
        // (`ListDocumentsHandler`, `DocumentParticipationFilter`): діюче надання, поза проєктами із забороною ролі.
        // Шукаються лише поля САМОГО документа (код, назва) — аркуші й таблиці поза наданням не називаються.
        // Без ознаки профілю — без бази (бюджет решти користувачів не змінюється).
        var participations = profile.HasDocumentParticipations
            ? await access.ActiveParticipationsAsync(profile, ct).ConfigureAwait(false)
            : null;

        // ✎ P-1129-ACCESS (3a): проєкти режиму власника «лише власні документи» — та сама множина, що в переліку.
        var documentsSearchable = profile.HasInAnyProject(Documents.ListDocumentsHandler.Permission);
        var owned = documentsSearchable
            ? Documents.ListDocumentsHandler.OwnedProjects(profile, Documents.ListDocumentsHandler.Permission)
            : [];
        var listed = documentsSearchable
            ? Documents.ListDocumentsHandler.ListedProjects(profile, Documents.ListDocumentsHandler.Permission)
            : null;
        var scope = new SearchScope(
            listed,
            PermissionCheck.IsGranted(profile, Templates.ListTemplatesHandler.Permission),
            PermissionCheck.IsGranted(profile, Registries.ListRegistriesHandler.Permission),

            // ⛔ S18: довідник із явною забороною не шукається (як і в його переліку).
            Registries.RegistryAccess.DeniedIds(profile),
            participations is { Count: > 0 } ? [.. participations.Keys] : null,
            participations is { Count: > 0 } ? profile.DeniedProjectIds() : null,
            owned.Count > 0 ? [.. owned.Order()] : null,
            owned.Count > 0 ? profile.UserId : 0,

            // ✎ P-1201-LIMITS (R3): та сама межа звуженої ролі, що в переліку.
            listed is null ? null : Documents.ListDocumentsHandler.RoleScopeOf(profile, listed, periodKey: null));

        var take = limit <= 0 ? DefaultLimit : Math.Min(limit, MaxLimit);
        var rows = await store.SearchAsync(term, scope, take, ct).ConfigureAwait(false);

        return [.. Interleave(rows)
            .Take(take)
            .Select(r => new SearchHitDto(r.Kind, r.Id, r.Code, r.Name?.Get(currentUser.Language) ?? r.Code))];
    }

    /// <summary>По одному з кожного типу по черзі: десять документів не витісняють шаблон.</summary>
    private static IEnumerable<SearchRow> Interleave(IReadOnlyList<SearchRow> rows)
    {
        var queues = rows.GroupBy(r => r.Kind, StringComparer.Ordinal).Select(g => new Queue<SearchRow>(g)).ToList();

        while (queues.Exists(q => q.Count > 0))
        {
            foreach (var queue in queues.Where(q => q.Count > 0))
            {
                yield return queue.Dequeue();
            }
        }
    }
}

/// <summary>Один збіг пошуку палітри. Маршрут будує клієнт за <paramref name="Kind"/>.</summary>
/// <param name="Kind"><c>document</c>, <c>template</c> або <c>registry</c>.</param>
/// <param name="Id">Ідентифікатор сутності.</param>
/// <param name="Code">Код; для документа — <c>BusinessKey</c>.</param>
/// <param name="Title">Назва мовою запиту; немає назви — код.</param>
public sealed record SearchHitDto(string Kind, long Id, string Code, string Title);
