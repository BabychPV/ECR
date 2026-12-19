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
                         ErrorCodes.Unauthorized, "Потрібна автентифікація.",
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

            // ✎ integ-pi-binding-next (огляд HIGH-3): «сирий» мапінг версії видаляється разом із нею. За мапінгом уже
            // зібрано точки PI (той самий предикат «сутність + шлях», що й DELETE мапінгу; ОДИН запит на всі мапінги) — його
            // НЕ видаляємо: за рішенням людини він переноситься на колонку версії-джерела з тим самим кодом і одиницею, щоб
            // точки лишились поясненими. Немає такої колонки — відмова з дією для людини. Мапінги — під XLOCK до коміту.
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

            // Перенесений мапінг — MappingRepointed (старий і новий стан), решта зниклих — MappingDeleted, як DELETE мапінгу.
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
    /// ✎ integ-pi-binding-next: подія журналу — мапінг чернетки із зібраними точками перенесено на колонку версії-джерела.
    /// </summary>
    public const string RepointedEventType = "MappingRepointed";

    /// <summary>
    /// 409: за тегом уже зібрано точки PI, а у версії-джерелі немає колонки з тим самим кодом і одиницею — переносити нікуди.
    /// </summary>
    /// <param name="version">Номер версії.</param>
    /// <param name="tag">Тег (поле джерела) першого такого мапінгу.</param>
    /// <param name="column">Код колонки чернетки.</param>
    /// <param name="count">Скільки таких мапінгів.</param>
    /// <returns>Виняток для кидка.</returns>
    internal static DomainException CollectedWithoutSourceColumn(string version, string tag, string column, int count)
        => new(
            ErrorCodes.TemplateFrozen,
            $"Чернетку {version} не можна відкинути: за тегом «{tag}» уже зібрано дані PI, а у версії-джерелі немає колонки «{column}» з тією ж одиницею ({count} мапінг.).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0409.discardCollectedNoSourceColumn",
                ["version"] = version,
                ["tag"] = tag,
                ["column"] = column,
                ["count"] = count,
            });

    /// <summary>
    /// ✎ integ-pi-binding-next AC-2: вид використання → ключ тексту відмови. Людина бачить, ЩО тримає версію (проєкти,
    /// дані документів, клон, мапінги джерел, структура інших версій), а не назви таблиць SQL; сирий перелік лишається в
    /// подробицях (<c>usages</c>) для діагностики. Перший за порядком вид — найважливіший для рішення людини.
    /// </summary>
    internal static readonly IReadOnlyList<(string MessageKey, Func<string, bool> Matches)> UsageKinds =
    [
        ("err.ECR-TMPL-0409.discardUsedBy.projects", t => t is "doc.Project" or "doc.ProjectTemplateVersion" or "doc.ProjectTemplate"),
        ("err.ECR-TMPL-0409.discardUsedBy.documents", t => t.StartsWith("doc.", StringComparison.Ordinal) || t.StartsWith("arc.", StringComparison.Ordinal)
                           || t.StartsWith("wf.", StringComparison.Ordinal) || t is "calc.SubmissionSnapshot" or "ext.CellSourceValue"),
        ("err.ECR-TMPL-0409.discardUsedBy.clone", t => t is "cfg.TemplateVersion"),
        ("err.ECR-TMPL-0409.discardUsedBy.mappings", t => t.StartsWith("ext.", StringComparison.Ordinal)),
    ];

    /// <summary>Ключ тексту відмови для виду використання; решта (структура інших версій, входи методик) — <c>structure</c>.</summary>
    /// <param name="tables">Таблиці, що тримають версію.</param>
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
            $"Версії шаблону {templateVersionId} не існує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                ["versionId"] = templateVersionId.ToString(CultureInfo.InvariantCulture),
            });
}
