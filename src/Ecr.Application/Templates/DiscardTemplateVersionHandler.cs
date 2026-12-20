// src/Ecr.Application/Templates/DiscardTemplateVersionHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Templates;

/// <summary>
/// Відкидає незавершену чернетку версії шаблону разом з її структурою
/// (<c>DELETE /template-versions/{id}</c>).
/// </summary>
/// <remarks>
/// ⛔ Лише чернетка (<see cref="Domain.Entities.Configuration.TemplateVersion.EnsureDiscardable"/>) і лише
/// та, на яку ніщо поза її конфігурацією не посилається: проєкт, документ, маршрут погодження, зріз,
/// мапінг інтеграції, вхід методики, клон від цієї чернетки. Перелік використань іде у відмову —
/// адміністратор бачить, що саме тримає версію. Каскад, блокування, перевірка й запис у журнал безпеки —
/// одна транзакція: видалення не комітиться без сліду (той самий вибір, що
/// <c>DeleteMethodologyVersionHandler</c>).
/// </remarks>
public sealed class DiscardTemplateVersionHandler(
    ITemplateVersionDiscardStore store,
    ICollectionStore sources,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    IMetadataCache metadataCache,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>
    /// Право — те саме, що на публікацію й виведення з обігу: незворотна дія над версією
    /// має ту саму вагу, що й випуск.
    /// </summary>
    public const string Permission = "Template.Publish";

    /// <summary>Тип події журналу безпеки.</summary>
    public const string DiscardedEventType = "TemplateVersionDiscarded";

    /// <summary>Відкидає чернетку.</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-TMPL-0404</c> — версії немає.</exception>
    /// <exception cref="DomainException"><c>ECR-TMPL-0409</c> — не чернетка або версію використовують.</exception>
    public async Task HandleAsync(int templateVersionId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         ErrorCodes.Unauthorized, "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            var version = await store.LockAsync(templateVersionId, innerCt).ConfigureAwait(false)
                          ?? throw VersionNotFound(templateVersionId);

            version.EnsureDiscardable();

            var usages = await store.FindUsagesAsync(templateVersionId, innerCt).ConfigureAwait(false);
            if (usages.Count > 0)
            {
                throw InUse(version.Version, usages);
            }

            // ✎ integ-pi-binding-next (review HIGH-3): a version's "raw" mapping is deleted together with it. If PI points were
            // already collected for the mapping (the same "entity + path" predicate as DELETE mapping; ONE query for all of them),
            // it is NOT deleted: per the human's decision it moves to the source version column with the same code and unit, so
            // the points stay explained. No such column: refusal that names the user's action. Mappings are under XLOCK until commit.
            var owned = await store.LockOwnedFieldMapsAsync(templateVersionId, innerCt).ConfigureAwait(false);
            var withData = owned.Count == 0
                ? []
                : await sources.MapsWithCollectedDataAsync([.. owned.Select(m => m.Id)], innerCt).ConfigureAwait(false);

            var repoint = await store.RepointFieldMapsToSourceAsync(
                templateVersionId, version.ClonedFromVersionId, withData, innerCt).ConfigureAwait(false);
            if (repoint.Unmatched.Count > 0)
            {
                var first = repoint.Unmatched[0];
                throw CollectedWithoutSourceColumn(
                    version.Version, owned.First(m => m.Id == first.FieldMapId).SourceField, first.ColumnCode, repoint.Unmatched.Count);
            }

            var deleted = await store.DeleteAsync(templateVersionId, innerCt).ConfigureAwait(false);

            // A moved mapping gets MappingRepointed (old and new state); the other removed ones get MappingDeleted, as DELETE mapping.
            var moved = repoint.Repointed.ToDictionary(r => r.FieldMapId);
            foreach (var map in owned.Where(m => moved.ContainsKey(m.Id)))
            {
                var target = moved[map.Id];
                await IntegrationConfigAudit.WriteAsync(
                    audit, clock, currentUser, IntegrationConfigAudit.FieldMapType, map.Id, RepointedEventType,
                    IntegrationConfigAudit.Snapshot(map),
                    IntegrationConfigAudit.Snapshot(map, target.NewColumnDefId),
                    IntegrationConfigAudit.Reason(
                        "integrationAudit.fieldMapRepointed", ("field", map.SourceField), ("version", version.Version)),
                    innerCt).ConfigureAwait(false);
            }

            foreach (var map in owned.Where(m => !moved.ContainsKey(m.Id)))
            {
                await IntegrationConfigAudit.WriteAsync(
                    audit, clock, currentUser, IntegrationConfigAudit.FieldMapType, map.Id, DeleteEntityFieldMapHandler.DeletedEventType,
                    IntegrationConfigAudit.Snapshot(map), newJson: null,
                    IntegrationConfigAudit.Reason("integrationAudit.fieldMapDeleted", ("field", map.SourceField), ("entity", map.SourceEntityId)),
                    innerCt).ConfigureAwait(false);
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    DiscardedEventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        templateVersionId,
                        templateId = version.TemplateId,
                        version = version.Version,
                        clonedFromVersionId = version.ClonedFromVersionId,
                        deleted,
                    }),
                    userId,
                    currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await metadataCache.InvalidateAsync(templateVersionId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ integ-pi-binding-next: audit event — a draft mapping with collected points was moved to a column of the source version.
    /// </summary>
    public const string RepointedEventType = "MappingRepointed";

    /// <summary>
    /// 409: PI points were already collected for the tag, and the source version has no column with the same code and unit.
    /// </summary>
    /// <param name="version">Version number.</param>
    /// <param name="tag">Tag (source field) of the first such mapping.</param>
    /// <param name="column">Code of the draft column.</param>
    /// <param name="count">How many such mappings.</param>
    /// <returns>Exception to throw.</returns>
    internal static DomainException CollectedWithoutSourceColumn(string version, string tag, string column, int count)
        => new(
            ErrorCodes.TemplateFrozen,
            $"Draft {version} cannot be discarded: PI data was already collected for tag '{tag}', and the source version has no column '{column}' with the same unit ({count} mapping(s)).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0409.discardCollectedNoSourceColumn",
                ["version"] = version,
                ["tag"] = tag,
                ["column"] = column,
                ["count"] = count,
            });

    /// <summary>
    /// ✎ integ-pi-binding-next AC-2: usage kind → refusal text key. The user sees WHAT holds the version (projects, document
    /// data, a clone, source mappings, structure of other versions), not SQL table names; the raw list stays in the details
    /// (<c>usages</c>) for diagnostics. The first kind in order is the most important for the user's decision.
    /// </summary>
    internal static readonly IReadOnlyList<(string MessageKey, Func<string, bool> Matches)> UsageKinds =
    [
        ("err.ECR-TMPL-0409.discardUsedBy.projects", t => t is "doc.Project" or "doc.ProjectTemplateVersion" or "doc.ProjectTemplate"),
        ("err.ECR-TMPL-0409.discardUsedBy.documents", t => t.StartsWith("doc.", StringComparison.Ordinal) || t.StartsWith("arc.", StringComparison.Ordinal)
                           || t.StartsWith("wf.", StringComparison.Ordinal) || t is "calc.SubmissionSnapshot" or "ext.CellSourceValue"),
        ("err.ECR-TMPL-0409.discardUsedBy.clone", t => t is "cfg.TemplateVersion"),
        ("err.ECR-TMPL-0409.discardUsedBy.mappings", t => t.StartsWith("ext.", StringComparison.Ordinal)),
    ];

    /// <summary>Refusal text key for a usage kind; the rest (other versions' structure, methodology inputs) is <c>structure</c>.</summary>
    /// <param name="tables">Tables that hold the version.</param>
    internal static string UsageMessageKey(IEnumerable<string> tables)
    {
        var list = tables.ToList();
        return UsageKinds.FirstOrDefault(k => list.Any(k.Matches)).MessageKey ?? "err.ECR-TMPL-0409.discardUsedBy.structure";
    }

    /// <summary>409: версію тримає щось поза її конфігурацією.</summary>
    /// <param name="version">Номер версії.</param>
    /// <param name="usages">Вид використання → кількість.</param>
    /// <returns>Виняток для кидка.</returns>
    internal static DomainException InUse(string version, IReadOnlyDictionary<string, int> usages)
    {
        var list = string.Join(", ", usages.OrderBy(u => u.Key, StringComparer.Ordinal)
            .Select(u => string.Create(CultureInfo.InvariantCulture, $"{u.Key}: {u.Value}")));

        return new DomainException(
            ErrorCodes.TemplateFrozen,
            $"Чернетку {version} не можна відкинути: на неї посилаються {list}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = UsageMessageKey(usages.Keys),
                ["version"] = version,
                ["usages"] = list,
            });
    }

    private static NotFoundException VersionNotFound(int templateVersionId)
        => new(
            ErrorCodes.TemplateNotFound,
            $"Template version {templateVersionId} does not exist.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                ["versionId"] = templateVersionId.ToString(CultureInfo.InvariantCulture),
            });
}
