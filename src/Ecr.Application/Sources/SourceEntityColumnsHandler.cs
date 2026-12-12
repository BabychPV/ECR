// src/Ecr.Application/Sources/SourceEntityColumnsHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>Спосіб читання й обрані колонки сутності збору — цілком (integ-pi-source-wizard lane 2).</summary>
/// <param name="ReadMethod">Спосіб читання.</param>
/// <param name="Sql">Власний запит — лише для <see cref="SourceReadMethod.Sql"/>.</param>
/// <param name="Columns">Обрані колонки в порядку показу; не обрані не зберігаються («не читається»).</param>
public sealed record SetSourceEntityColumnsCommand(
    SourceReadMethod ReadMethod,
    string? Sql,
    IReadOnlyList<SourceEntityColumnDto>? Columns);

/// <summary>
/// Зберігає спосіб читання й обрані колонки з ролями сутності збору (крок 3 майстра). Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⚠ Порядок відмов: 403 → 404 сутності → 422 (запит не лише SELECT — <c>querySelectOnly</c>; набір колонок —
/// <c>sourceColumns*</c>; зміна ключа після синку — <c>keyAttributeLocked</c>). Роль <c>Key</c> пише й атрибут ключа, тож
/// правило «ключ не змінюється, коли за ним уже є синхронізовані записи» діє й тут. Без змін — без запису в журнал. До
/// джерела не звертається: колонки й типи бере з тіла (їх показав каталог, lane 1). If-Match немає з тієї ж причини, що й
/// у сусідніх <c>PUT /sources/{id}/…</c>: у <c>ext.SourceEntity</c> немає <c>RowVersion</c>.
/// </remarks>
public sealed class SetSourceEntityColumnsHandler(
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Операція в журналі структурних змін.</summary>
    public const string AuditOperation = "SetSourceEntityColumns";

    /// <summary>Ключ причини в журналі.</summary>
    public const string ReasonKey = "integrationAudit.sourceColumnsChanged";

    /// <summary>Відмова: власний запит — не один SELECT (<c>D-44</c>).</summary>
    public const string SelectOnlyKey = "err.ECR-REQ-0422.sourceColumnsSelectOnly";

    /// <summary>Відмова: власний запит без меж <c>@PeriodStart</c>/<c>@PeriodEnd</c> (lane 3, межа навантаження PI).</summary>
    public const string PeriodBoundsKey = "err.ECR-REQ-0422.sourceColumnsPeriodBounds";

    /// <summary>Чи читає запит обидві межі періоду (той самий розбір, що й адаптер — <see cref="SqlTextScanner"/>).</summary>
    /// <param name="sql">Текст запиту.</param>
    public static bool HasPeriodBounds(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var names = SqlTextScanner.Parameters(sql).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Contains("PeriodStart") && names.Contains("PeriodEnd");
    }

    /// <summary>Замінює спосіб читання й набір колонок.</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="command">Спосіб, запит, колонки.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає <c>Integration.Manage</c>.</exception>
    /// <exception cref="NotFoundException">Сутності немає або вона вимкнена.</exception>
    /// <exception cref="DomainException"><c>ECR-REQ-0422</c>: запит, набір колонок чи заблокований ключ.</exception>
    public async Task<SourceEntityDto> HandleAsync(int sourceEntityId, SetSourceEntityColumnsCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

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
                    ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        // ⛔ D-44: запит людини — лише читання; те саме правило адаптер повторює перед кожним читанням.
        if (command.ReadMethod == SourceReadMethod.Sql && !string.IsNullOrWhiteSpace(command.Sql)
            && !SqlTextScanner.IsSelectOnly(command.Sql))
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                "Запит сутності має бути одним SELECT: інші оператори не виконуються (D-44).",
                new Dictionary<string, object?> { ["messageKey"] = SelectOnlyKey });
        }

        // ✎ integ-pi-source-wizard lane 3 (навантаження PI): запит сутності читає ОБИДВІ межі періоду — без них кожне
        // читання сканувало б усе джерело (адаптер повторює перевірку перед читанням).
        if (command.ReadMethod == SourceReadMethod.Sql && !string.IsNullOrWhiteSpace(command.Sql)
            && !HasPeriodBounds(command.Sql))
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                "Запит сутності має читати межі @PeriodStart і @PeriodEnd: читання без меж періоду не виконується.",
                new Dictionary<string, object?> { ["messageKey"] = PeriodBoundsKey });
        }

        var before = IntegrationConfigAudit.Snapshot(entity);
        var keyBefore = entity.KeyAttribute;
        entity.ConfigureColumns(
            command.ReadMethod,
            command.Sql,
            [.. (command.Columns ?? []).Select(c => (c.ColumnName, c.Role, c.EcrName, c.DataType))]);
        var after = IntegrationConfigAudit.Snapshot(entity);

        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return SourceEntityDto.From(entity);
        }

        // Той самий запобіжник, що й у SetSourceEntityKeyAttributeHandler: ключ — ExternalId записів довідника й
        // ідентифікатор подій; зміна після синку зробила б наявні записи «зниклими» і завела б дублікати.
        if (!string.Equals(keyBefore, entity.KeyAttribute, StringComparison.Ordinal)
            && await sources.HasSyncedKeysAsync(entity.Id, ct).ConfigureAwait(false))
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                $"Ключову колонку сутності {entity.Code} не змінено: за ключем {keyBefore ?? "ID"} уже є синхронізовані записи.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = SetSourceEntityKeyAttributeHandler.KeyLockedKey,
                    ["entity"] = entity.Code,
                });
        }

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await sources.SaveSourceEntityAsync(entity, innerCt).ConfigureAwait(false);

            await IntegrationConfigAudit.WriteAsync(
                audit, clock, currentUser, IntegrationConfigAudit.SourceEntityType, entity.Id, AuditOperation,
                before, after,
                reason: IntegrationConfigAudit.Reason(
                    ReasonKey,
                    ("entity", entity.Code),
                    ("count", entity.Columns.Count.ToString(CultureInfo.InvariantCulture)),
                    ("method", command.ReadMethod.ToString())),
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return SourceEntityDto.From(entity);
    }
}
