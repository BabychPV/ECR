// src/Ecr.Application/Sources/ResolveSourceElementIdsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>
/// ✎ all1217-pi-data-flow: звірка ID елементів AF сутностей збору з'єднання. Імена елементів AF не унікальні (живе джерело:
/// два «1300-EDV-001» у різних гілках), а збір адресував елемент іменем — і читав «якийсь» з однойменних. Тепер сутність
/// елемента / атрибута елемента тримає ID (<see cref="SourceEntity.ExternalElementId"/>), збір читає за ним.
/// Право <c>Integration.Manage</c>. Типово — пробний прогін (звіт); <c>apply</c> — запис з журналом структурних змін.
/// </summary>
/// <remarks>
/// <para>Правила, по черзі, для рядків виду <c>Element</c>/<c>Attribute</c>, ще не <see cref="SourceElementIdState.Resolved"/>:</para>
/// <list type="number">
/// <item>шлях <c>?element=ID</c> (вибір у каталозі за ID) — ID без звернення до PI (те саме робить міграція);</item>
/// <item>інакше — елементи з іменем <see cref="SourceEntity.ElementName"/> у джерелі: один — <see cref="SourceElementIdState.Resolved"/>;
/// кілька — <see cref="SourceElementIdState.Ambiguous"/> з переліком кандидатів (ID + шляхи) для адміністратора, ⛔ БЕЗ вгадування;
/// нуль — <see cref="SourceElementIdState.NotFound"/>;</item>
/// <item>каталог не відповів у межу чи відмовив — рядок не змінюється (<see cref="ReasonCatalogUnavailable"/>);
/// транспорт без каталогу об'єктів — <see cref="ReasonNotSupported"/>.</item>
/// </list>
/// Вибір адміністратора — <see cref="ChooseAsync"/>: лише ID з переліку кандидатів того самого імені.
/// </remarks>
public sealed class ResolveSourceElementIdsHandler(
    ICollectionStore sources,
    IDataSourceStore dataSources,
    IEnumerable<ISourceObjectCatalog> catalogs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    SourceCatalogPolicy catalogPolicy)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "ResolveSourceElementId";

    /// <summary>Ключ причини в журналі.</summary>
    public const string AuditReasonKey = "integrationAudit.elementIdResolved";

    /// <summary>Причина: ID уже визначено.</summary>
    public const string ReasonResolved = "resolved";

    /// <summary>Причина: ID з навігаційного токена <c>?element=ID</c>.</summary>
    public const string ReasonToken = "token";

    /// <summary>Причина: один елемент з таким іменем.</summary>
    public const string ReasonUnique = "unique";

    /// <summary>Причина: кілька елементів з таким іменем — обирає адміністратор.</summary>
    public const string ReasonAmbiguous = "ambiguous";

    /// <summary>Причина: елемента з таким іменем у джерелі немає.</summary>
    public const string ReasonNotFound = "notFound";

    /// <summary>Причина: каталог не відповів — рядок не змінено.</summary>
    public const string ReasonCatalogUnavailable = "catalogUnavailable";

    /// <summary>Причина: транспорт з'єднання не має каталогу елементів за іменем.</summary>
    public const string ReasonNotSupported = "notSupported";

    /// <summary>Ключ відмови вибору: ID не з переліку кандидатів імені.</summary>
    public const string ElementIdInvalidKey = "err.ECR-REQ-0422.elementIdInvalid";

    /// <summary>Будує звіт звірки і, якщо <paramref name="apply"/>, записує визначені стани.</summary>
    /// <param name="dataSourceId">З'єднання.</param>
    /// <param name="apply"><c>false</c> — лише звіт; <c>true</c> — запис.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">З'єднання немає.</exception>
    public async Task<SourceElementIdReport> HandleAsync(int dataSourceId, bool apply, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct)
            .ConfigureAwait(false);

        var dataSource = await ListDataSourcesHandler.FindAsync(dataSources, dataSourceId, ct).ConfigureAwait(false);
        var all = await sources.ListSourceEntitiesForReclassifyAsync(dataSource.Id, ct).ConfigureAwait(false);
        var catalog = catalogs.FirstOrDefault(c => c.Transport == dataSource.Transport);

        var items = new List<SourceElementIdItem>();
        var changes = new List<(SourceEntity Entity, SourceElementIdState To, string? ElementId)>();
        var lookups = new Dictionary<string, IReadOnlyList<SourceElementCandidate>?>(StringComparer.OrdinalIgnoreCase);

        using var deadline = catalogPolicy.StartDeadline();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        foreach (var entity in all.Where(e => e.AddressesElement).OrderBy(e => e.Id))
        {
            if (entity.ElementIdState == SourceElementIdState.Resolved)
            {
                items.Add(Item(entity, entity.ElementIdState, entity.ExternalElementId, ReasonResolved, []));
                continue;
            }

            if (TokenId(entity.EntityPath) is { } token)
            {
                items.Add(Item(entity, SourceElementIdState.Resolved, token, ReasonToken, []));
                changes.Add((entity, SourceElementIdState.Resolved, token));
                continue;
            }

            if (catalog is null)
            {
                items.Add(Item(entity, entity.ElementIdState, null, ReasonNotSupported, []));
                continue;
            }

            if (!lookups.TryGetValue(entity.ElementName, out var candidates))
            {
                candidates = await LookupAsync(catalog, dataSource.Id, entity.ElementName, bounded, ct).ConfigureAwait(false);
                lookups[entity.ElementName] = candidates;
            }

            var (to, id, reason) = candidates switch
            {
                null => (entity.ElementIdState, (string?)null, ReasonCatalogUnavailable),
                [] => (SourceElementIdState.NotFound, null, ReasonNotFound),
                [var only] => (SourceElementIdState.Resolved, only.ElementId, ReasonUnique),
                _ => (SourceElementIdState.Ambiguous, null, ReasonAmbiguous),
            };

            items.Add(Item(entity, to, id, reason, to == SourceElementIdState.Ambiguous ? candidates! : []));
            if (candidates is not null && (to != entity.ElementIdState || id != entity.ExternalElementId))
            {
                changes.Add((entity, to, id));
            }
        }

        if (apply && changes.Count > 0)
        {
            await WriteAsync(dataSource.Code, changes, ct).ConfigureAwait(false);
        }

        return new SourceElementIdReport(dataSource.Id, apply && changes.Count > 0, items);
    }

    /// <summary>Вибір адміністратора для неоднозначного (чи будь-якого) імені: ID лише з переліку кандидатів цього імені.</summary>
    /// <param name="sourceEntityId">Сутність збору (елемент чи атрибут елемента).</param>
    /// <param name="elementId">ID елемента з переліку кандидатів.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">Сутності немає.</exception>
    /// <exception cref="DomainException"><c>elementIdInvalid</c>: вид не адресує елемент чи ID не з кандидатів імені.</exception>
    public async Task<SourceElementIdItem> ChooseAsync(int sourceEntityId, string? elementId, CancellationToken ct)
    {
        await PermissionCheck
            .RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct)
            .ConfigureAwait(false);

        var entity = await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = sourceEntityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        var dataSource = await ListDataSourcesHandler.FindAsync(dataSources, entity.DataSourceId, ct).ConfigureAwait(false);
        var catalog = catalogs.FirstOrDefault(c => c.Transport == dataSource.Transport);
        var chosen = elementId?.Trim();

        if (!entity.AddressesElement || catalog is null || string.IsNullOrEmpty(chosen))
        {
            throw Invalid(entity);
        }

        using var deadline = catalogPolicy.StartDeadline();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var candidates = await LookupAsync(catalog, dataSource.Id, entity.ElementName, bounded, ct).ConfigureAwait(false)
            ?? throw SourceObjectCatalogHandler.Unavailable(
                dataSource, catalogPolicy.Timeout, "err.ECR-INT-0503.catalogUnavailable", "не відповіло");

        var match = candidates.FirstOrDefault(c => string.Equals(c.ElementId, chosen, StringComparison.OrdinalIgnoreCase))
                    ?? throw Invalid(entity);

        await WriteAsync(dataSource.Code, [(entity, SourceElementIdState.Resolved, match.ElementId)], ct).ConfigureAwait(false);

        return Item(entity, SourceElementIdState.Resolved, match.ElementId, ReasonResolved, []);
    }

    /// <summary>ID з навігаційного токена <c>?element=ID</c>; інакше <c>null</c>.</summary>
    public static string? TokenId(string? entityPath)
    {
        const string prefix = "?element=";
        return entityPath is { } path
               && path.StartsWith(prefix, StringComparison.Ordinal)
               && path[prefix.Length..].Trim() is { Length: > 0 and <= SourceEntity.MaxExternalElementIdLength } id
            ? id
            : null;
    }

    private async Task WriteAsync(
        string connection, IReadOnlyList<(SourceEntity Entity, SourceElementIdState To, string? ElementId)> changes, CancellationToken ct)
        => await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            foreach (var (entity, to, id) in changes)
            {
                var before = Snapshot(entity);
                switch (to)
                {
                    case SourceElementIdState.Resolved:
                        entity.SetElementId(id!);
                        break;
                    case SourceElementIdState.Ambiguous:
                        entity.MarkElementIdAmbiguous();
                        break;
                    case SourceElementIdState.NotFound:
                        entity.MarkElementIdNotFound();
                        break;
                    default:
                        continue;
                }

                await sources.SaveSourceEntityAsync(entity, innerCt).ConfigureAwait(false);
                await IntegrationConfigAudit.WriteAsync(
                        audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, entity.Id, AuditOperation,
                        before, Snapshot(entity),
                        IntegrationConfigAudit.Reason(
                            AuditReasonKey, ("entity", entity.Code), ("state", to.ToString()), ("connection", connection)),
                        innerCt)
                    .ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

    /// <summary>Знімок для журналу (DTO містить ID елемента і стан).</summary>
    private static string Snapshot(SourceEntity entity) => IntegrationConfigAudit.Snapshot(entity);

    /// <summary>Кандидати імені; <c>null</c> — каталог не відповів у межу чи відмовив («не знаємо»).</summary>
    private static async Task<IReadOnlyList<SourceElementCandidate>?> LookupAsync(
        ISourceObjectCatalog catalog, int dataSourceId, string name, CancellationTokenSource bounded, CancellationToken ct)
    {
        if (bounded.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }

        try
        {
            var found = await catalog.FindElementsByNameAsync(dataSourceId, name, bounded.Token).ConfigureAwait(false);
            return bounded.IsCancellationRequested ? null : found;
        }
#pragma warning disable CA1031 // Відмова чужої системи — «не знаємо» для рядка, а не збій команди.
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static SourceElementIdItem Item(
        SourceEntity entity, SourceElementIdState to, string? elementId, string reason, IReadOnlyList<SourceElementCandidate> candidates)
        => new(entity.Id, entity.Code, entity.ElementName, entity.ElementIdState, to, elementId, reason, candidates);

    private static DomainException Invalid(SourceEntity entity)
        => new(
            ErrorCodes.RequestInvalid,
            $"ID елемента для сутності {entity.Code} — лише з переліку елементів з іменем «{entity.ElementName}».",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ElementIdInvalidKey,
                ["entity"] = entity.Code,
                ["max"] = SourceEntity.MaxExternalElementIdLength,
            });
}

/// <summary>✎ all1217-pi-data-flow: звіт звірки ID елементів з'єднання.</summary>
/// <param name="DataSourceId">З'єднання.</param>
/// <param name="Applied">Зміни записано.</param>
/// <param name="Items">Рядок на кожну сутність, що адресує елемент.</param>
public sealed record SourceElementIdReport(int DataSourceId, bool Applied, IReadOnlyList<SourceElementIdItem> Items);

/// <summary>Рядок звіту звірки.</summary>
/// <param name="SourceEntityId">Сутність збору.</param>
/// <param name="Code">Код (показ).</param>
/// <param name="ElementName">Ім'я елемента, за яким шукали.</param>
/// <param name="From">Стан до.</param>
/// <param name="To">Стан після (у пробному прогоні — запланований).</param>
/// <param name="ElementId">Визначений ID; <c>null</c> — немає.</param>
/// <param name="Reason">Причина (<see cref="ResolveSourceElementIdsHandler"/>.<c>Reason*</c>).</param>
/// <param name="Candidates">Кандидати неоднозначного імені — для вибору адміністратором.</param>
public sealed record SourceElementIdItem(
    int SourceEntityId,
    string Code,
    string ElementName,
    SourceElementIdState From,
    SourceElementIdState To,
    string? ElementId,
    string Reason,
    IReadOnlyList<SourceElementCandidate> Candidates);
