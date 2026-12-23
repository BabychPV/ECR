using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Зведення переліку документів за період (<c>BE-09</c>). Право <c>Document.View</c>.</summary>
public sealed class GetDocumentListSummaryHandler(
    IDocumentListSummaryStore summary, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Лічильники по документах, які користувач БАЧИТЬ.</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="periodKey">Період; без нього стан документа не визначений (<c>D-93</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentListSummaryResponse> HandleAsync(
        int? projectId, int periodKey, CancellationToken ct)
        => HandleAsync(projectId, periodKey, year: null, ct);

    /// <summary>
    /// ✎ 2026-11-07 Period clarity: те саме за місяць (<paramref name="periodKey"/>) АБО за рік (<paramref name="year"/>
    /// без місяця) — правило року те саме, що й у фільтра стану переліку (<c>02-contracts.md</c>, «Period clarity»).
    /// Без обох — 422 <c>documentStateNeedsPeriod</c>; рік поза <c>2000..2999</c> — 422 <c>documentYearOutOfRange</c>.
    /// Місяць важить більше за рік.
    /// </summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="periodKey">Місяць; <c>null</c> — рахувати за роком.</param>
    /// <param name="year">Рік (лише без <paramref name="periodKey"/>).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<DocumentListSummaryResponse> HandleAsync(
        int? projectId, int? periodKey, int? year, CancellationToken ct)
    {
        if (periodKey is null && year is null)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Зведення стану потребує періоду або року.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.documentStateNeedsPeriod" });
        }

        if (periodKey is null && year is < ListDocumentsHandler.MinYear or > ListDocumentsHandler.MaxYear)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Рік {year} поза межами {ListDocumentsHandler.MinYear}..{ListDocumentsHandler.MaxYear}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.documentYearOutOfRange",
                    ["min"] = ListDocumentsHandler.MinYear.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["max"] = ListDocumentsHandler.MaxYear.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, ListDocumentsHandler.Permission, ct)
            .ConfigureAwait(false);

        if (periodKey is null)
        {
            var readable = ListDocumentsHandler.ListedProjects(profile, ListDocumentsHandler.Permission);

            // ⚠ Межі читача без періоду (ключ 0) — рівно як перелік за рік (`ListDocumentsHandler.ReaderBoundsAsync`).
            var yearRestrictions = await RestrictionsAsync(profile, projectId, readable, null, ct, year).ConfigureAwait(false);

            return await summary
                .SummarizeYearAsync(projectId, year!.Value, readable, yearRestrictions, profile.UserId, ct)
                .ConfigureAwait(false);
        }

        return await MonthAsync(profile, projectId, periodKey.Value, ct).ConfigureAwait(false);
    }

    private async Task<DocumentListSummaryResponse> MonthAsync(
        AccessProfile profile, int? projectId, int periodKey, CancellationToken ct)
    {
        // ⛔ Межа видимості — ТА САМА функція, що й у переліку, і йде вона в
        // ЗАПИТ: смуга, порахована по всіх проєктах, розійшлася б із таблицею
        // під нею і розкрила б, скільки документів у чужих проєктах (§3.3).
        // ФВ-6.14: лише проєкти, де є і право перегляду.
        var visibleProjects = ListDocumentsHandler.ListedProjects(profile, ListDocumentsHandler.Permission);

        var period = PeriodKey.Parse(periodKey).Value;

        // ⛔ Аркуш, схований від читача, не вносить свій стан у зведення документа: інакше
        // «Відхилено» невидимого аркуша робить документ відхиленим для того, хто його не бачить.
        var restrictions = await RestrictionsAsync(profile, projectId, visibleProjects, periodKey, ct)
            .ConfigureAwait(false);

        return await summary
            .SummarizeAsync(projectId, period, visibleProjects, restrictions, profile.UserId, ct)
            .ConfigureAwait(false);
    }

    /// <summary><c>null</c> — читач без обмежень (нуль запитів); інакше межі по кожному його проєкту.</summary>
    private async Task<SummaryRestrictions?> RestrictionsAsync(
        AccessProfile profile, int? projectId, IReadOnlyCollection<int> visibleProjects, int? periodKey,
        CancellationToken ct, int? year = null)
    {
        // ✎ P-1201-LIMITS (R3): межа звуженої ролі — та сама, що в переліку (`ListDocumentsHandler.RoleScopeOf`).
        var roleScope = ListDocumentsHandler.RoleScopeOf(profile, visibleProjects, periodKey);
        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return roleScope is null ? null : new SummaryRestrictions([], [], RoleScope: roleScope);
        }

        // ⛔ D-444: межі ПРОЄКТУ — лише за ролями (як `ListDocumentsHandler.HiddenFilterAsync`): зразок проєкту може
        // бути документом-наданням учасника, і його межі розкрили б схований аркуш в інших документах проєкту.
        // ✎ P-1129-ACCESS (3a): проєкти «лише власні документи» — та сама множина й ті самі межі (за власним документом),
        // що в переліку (`ListDocumentsHandler.OwnedProjects`).
        var owned = ListDocumentsHandler.OwnedProjects(profile, ListDocumentsHandler.Permission);
        var scopes = await DocumentSheetVisibility
            .ProjectScopesAsync(summary, access, profile.WithoutParticipations(), visibleProjects, owned, projectId, periodKey, ct)
            .ConfigureAwait(false);
        var ownedInScope = owned.Where(p => projectId is null || p == projectId).Order().ToList();

        var hidden = new List<(DocumentSlice Slice, string SheetCode)>();
        var narrowed = new List<DocumentSlice>();
        foreach (var (slice, scope) in scopes)
        {
            var codes = scope.HiddenSheetCodes();
            hidden.AddRange(codes.Select(c => (slice, c)));
            if (DocumentSheetVisibility.IsProjectNarrowed(scope) || DocumentSheetVisibility.HidesInSomeMonth(profile, scope, year))
            {
                narrowed.Add(slice);
            }
        }

        return new SummaryRestrictions(
            hidden, narrowed, await ParticipantsAsync(access, profile, periodKey ?? 0, year, ct).ConfigureAwait(false),
            ownedInScope.Count > 0 ? ownedInScope : null,
            roleScope);
    }

    /// <summary>
    /// D-444 (AN-131): документи учасника для зведення — з ВЛАСНИМИ межами кожного (схований аркуш документа-надання
    /// не вносить стан); <c>null</c> — надань немає (без ознаки профілю — без бази). Та сама множина й ті самі межі,
    /// що в переліку (<c>ListDocumentsHandler</c>, фільтр стану).
    /// </summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль читача.</param>
    /// <param name="periodKey">Період зведення.</param>
    /// <param name="year">Year of a summary without a period.</param>
    /// <param name="ct">Токен скасування.</param>
    private static async Task<ParticipantSummaryScope?> ParticipantsAsync(
        IAccessDecisionService access, AccessProfile profile, int periodKey, int? year, CancellationToken ct)
    {
        var scopes = await DocumentSheetVisibility.ParticipantScopesAsync(access, profile, periodKey, ct).ConfigureAwait(false);
        if (scopes.Count == 0)
        {
            return null;
        }

        // ✎ D-446: застарілі результати — лише документи, видимі учасникові цілком (та сама умова, що виключає частково
        // схований документ-надання з фільтра `resultsStale` у переліку).
        // ✎ P45: «З зауваженнями» — за правилом лічильника помилок рядка (`DocumentSheetVisibility.For`, `IsNarrowed`):
        // жодної схованої таблиці чи колонки тут, а схований аркуш СКЛАДУ документа запит відкидає сам (склад знає база).
        var limited = scopes.Where(s => DocumentSheetVisibility.HidesInSomeMonth(profile, s.Value, year)).Select(s => s.Key).ToHashSet();
        return new ParticipantSummaryScope(
            [.. scopes.Keys],
            profile.DeniedProjectIds(),
            [.. scopes.SelectMany(s => s.Value.HiddenSheetCodes().Select(code => (s.Key, code)))],
            [.. scopes.Where(s => !DocumentSheetVisibility.IsProjectNarrowed(s.Value) && !limited.Contains(s.Key)).Select(s => s.Key).Order()],
            [.. scopes.Where(s => s.Value.HiddenTableIds().Count == 0 && s.Value.HiddenColumnIds().Count == 0 && !limited.Contains(s.Key))
                .Select(s => s.Key).Order()]);
    }
}
