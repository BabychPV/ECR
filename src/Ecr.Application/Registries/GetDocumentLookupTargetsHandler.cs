// src/Ecr.Application/Registries/GetDocumentLookupTargetsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Groups;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Registries;

/// <summary>
/// Цілі Lookup ОДНОГО документа (<c>GET /registries?documentId=</c>): лише довідники його колонок і полів шапки, записи яких
/// читач може обирати в цьому документі — <c>Registry.View</c> глобально або з ролі на проєкт документа (P48), чи грант.
/// </summary>
/// <remarks>
/// ⛔ P-1201-VERIFY-LIVE. <c>Registry.View</c> ролі, призначеної на проєкт, розділу «Довідники» не відкриває (глобальне право,
/// <c>PermissionScopes.Global</c>), тож заступник отримував 403 на перелік цілей — при тому, що записи й запис комірки були
/// дозволені. Тут рівно те, що потрібно піцкеру: без полів опису, лічильників, використання й чернеток. Правило вибору — те
/// саме, що в записах і в PATCH (<see cref="LookupTargetMatcher.MayChoose"/>): заборона довідника сильніша за все.
/// ⚠ У документа є цілі, а обирати нема чого — <c>403 Registry.View</c>, як у переліку: мовчазна порожнеча читалася б як
/// «довідник не наповнили». Невидимий документ — 404.
/// </remarks>
public sealed class GetDocumentLookupTargetsHandler(
    IRegistryStore registries,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IPermitTypeStore? permits = null,
    IPermitGroupStore? permitGroups = null)
{
    /// <summary>Проєктне право, за яким читач бачить документ.</summary>
    public const string Permission = "Document.View";

    /// <summary>Читає цілі документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="includePermitHeaders">Додати шапки опублікованих типів дозволів і активні групи (як у переліку).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException">Документ невидимий чи неіснуючий — <c>ECR-DOC-0404</c>.</exception>
    /// <exception cref="AccessDeniedException">Жодної цілі документа читач обирати не може.</exception>
    public async Task<IReadOnlyList<RegistryDefDto>> HandleAsync(long documentId, bool includePermitHeaders, CancellationToken ct)
    {
        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401", "Authentication required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var targets = scope.LookupRegistryIds();
        if (targets.Count == 0)
        {
            return [];
        }

        var chooser = access.ForChoosingIn(profile, documentId);
        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false))
            .Where(d => targets.Contains(d.Id) && LookupTargetMatcher.MayChoose(chooser, d.Id, scope.ProjectId))
            .ToList();
        if (definitions.Count == 0)
        {
            throw RegistryAccess.Denied(ListRegistriesHandler.Permission);
        }

        // Приховані реєстри дозволів — за тими самими правилами, що в переліку: шапки й активні групи лише з прапором.
        IReadOnlySet<int> hidden = permits is null
            ? new HashSet<int>()
            : await permits.ListHiddenRegistryIdsAsync(ct).ConfigureAwait(false);
        IReadOnlySet<int> headers = permits is not null && includePermitHeaders
            ? await permits.ListPublishedHeaderRegistryIdsAsync(ct).ConfigureAwait(false)
            : new HashSet<int>();
        var groups = permitGroups is null
            ? new Dictionary<int, PermitGroupBrief>()
            : (await permitGroups.ListBriefAsync(ct).ConfigureAwait(false)).ToDictionary(g => g.RegistryDefId);

        return
        [
            .. definitions
                .Where(d => groups.TryGetValue(d.Id, out var group)
                    ? includePermitHeaders && group.IsActive
                    : !hidden.Contains(d.Id) || headers.Contains(d.Id))
                .Select(d => Target(d, groups.GetValueOrDefault(d.Id), headers.Contains(d.Id))),
        ];
    }

    private static RegistryDefDto Target(RegistryDef definition, PermitGroupBrief? group, bool isHeader)
        => new(
            definition.Id,
            definition.Code,
            definition.NameL10n,
            IsHierarchical: definition.Fields.Any(f => f.RefRegistryDefId == definition.Id),
            definition.IsTemporal,
            definition.SourceKind,
            Fields: [],
            DescriptionL10n: group?.DescriptionL10n,
            Kind: group is not null
                ? RegistryDefKind.PermitGroup
                : isHeader ? RegistryDefKind.PermitHeader : RegistryDefKind.Dictionary);
}