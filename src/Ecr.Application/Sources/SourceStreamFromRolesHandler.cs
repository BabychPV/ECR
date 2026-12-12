// src/Ecr.Application/Sources/SourceStreamFromRolesHandler.cs
using System.Globalization;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources;

/// <summary>Частина конфігурації потоку розрахунку, яку дають ролі колонок сутності (призначення A майстра PI).</summary>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="SourceEntityId">Сутність збору.</param>
/// <param name="EventIdColumn">Колонка ролі Key.</param>
/// <param name="KeyColumns">Ключ рядка — колонка Key.</param>
/// <param name="RangeColumn">Колонка ролі Start (фільтр діапазону, місяць події).</param>
/// <param name="DateColumn">Колонка ролі Start (дата рядка — версія методології).</param>
/// <param name="ModifiedColumn">Колонка ролі ChangedAt (водяний знак); <c>null</c> — немає.</param>
/// <param name="Query">Власний запит сутності (спосіб Sql); <c>null</c> — типовий запит вʼюхи.</param>
/// <param name="ViewColumns">Колонки вигляду <c>Input</c>: решта обраних колонок під назвами ECR.</param>
public sealed record SourceStreamFromRolesDto(
    int DataSourceId,
    int SourceEntityId,
    string EventIdColumn,
    IReadOnlyList<string> KeyColumns,
    string? RangeColumn,
    string? DateColumn,
    string? ModifiedColumn,
    string? Query,
    IReadOnlyList<CalcSubjectViewColumnDto> ViewColumns);

/// <summary>«Add input from PI»: сутність збору стає входом наявного потоку.</summary>
/// <param name="SourceEntityId">Сутність збору з ролями колонок.</param>
public sealed record AddCalcSubjectInputRequest(int SourceEntityId);

/// <summary>
/// ✎ integ-pi-source-wizard lane 5 (призначення A): конфігурація потоку розрахунку з ролей колонок сутності — Key → ID
/// події і ключ рядка, Start → діапазон і дата рядка, ChangedAt → водяний знак, решта → колонки вигляду з назвами ECR.
/// </summary>
/// <remarks>
/// Нічого не вигадує поза ролями: методологія, проєкти, правила й розклад потоку лишаються такими, як їх задано на сторінці
/// потоку. Запис іде наявним шляхом (<see cref="CalcSubjectStreamService.UpdateAsync"/>) — з тією самою перевіркою колонок
/// на перших рядках вʼюхи; тіньовий режим і перемикання потоку не чіпаються. Права: читання ролей — <c>Integration.Manage</c>;
/// запис — <c>Integration.Manage</c> і <c>Calculation.ManageSourceBinding</c>.
/// </remarks>
public sealed class SourceStreamFromRolesHandler(
    ICollectionStore sources,
    CalcSubjectStreamService streams,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Вид колонки вигляду, яку дають ролі.</summary>
    public const string InputKind = "Input";

    /// <summary>Друге право на зміну потоку (як у зв'язку джерела з документом).</summary>
    public const string SourceBindingPermission = "Calculation.ManageSourceBinding";

    /// <summary>Конфігурація потоку з ролей сутності (без запису).</summary>
    /// <param name="sourceEntityId">Сутність збору.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<SourceStreamFromRolesDto> GetAsync(int sourceEntityId, CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct).ConfigureAwait(false);
        return FromRoles(await FindAsync(sourceEntityId, ct).ConfigureAwait(false));
    }

    /// <summary>Робить сутність входом потоку: поля джерела потоку — з ролей, решта конфігурації — як була.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="request">Сутність.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectStreamDto> AddInputAsync(int calcSubjectId, AddCalcSubjectInputRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await PermissionCheck.RequireAsync(access, currentUser, CreateSourceEntityHandler.Permission, ct).ConfigureAwait(false);
        // ⛔ Створення/зміна потоку — Integration.Manage І Calculation.ManageSourceBinding (#1137 SRC-4; там же — у UpdateAsync).
        await PermissionCheck.RequireAsync(access, currentUser, SourceBindingPermission, ct).ConfigureAwait(false);

        var roles = FromRoles(await FindAsync(request.SourceEntityId, ct).ConfigureAwait(false));
        var current = await streams.GetAsync(calcSubjectId, ct).ConfigureAwait(false);
        return await streams.UpdateAsync(calcSubjectId, Apply(current, roles), ct).ConfigureAwait(false);
    }

    /// <summary>Поля потоку з ролей. Публічний для тестів.</summary>
    /// <param name="entity">Сутність з ролями колонок.</param>
    /// <exception cref="DomainException"><c>ECR-REQ-0422</c> <see cref="SourceDryRunHandler.NoColumnsKey"/>: немає ролей, Key чи Start.</exception>
    public static SourceStreamFromRolesDto FromRoles(SourceEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var key = entity.Columns.FirstOrDefault(c => c.Role == SourceColumnRole.Key);
        var start = entity.Columns.FirstOrDefault(c => c.Role == SourceColumnRole.Start);
        if (entity.ReadMethod is null || key is null || start is null)
        {
            throw new DomainException(
                ErrorCodes.RequestInvalid,
                $"Сутність {entity.Code} не має способу читання з колонками Key і Start: потоку з неї не побудувати.",
                new Dictionary<string, object?> { ["messageKey"] = SourceDryRunHandler.NoColumnsKey });
        }

        var modified = entity.Columns.FirstOrDefault(c => c.Role == SourceColumnRole.ChangedAt)?.ColumnName;
        var viewColumns = entity.Columns
            .Where(c => c.Role is not (SourceColumnRole.Key or SourceColumnRole.Start or SourceColumnRole.ChangedAt))
            .OrderBy(c => c.Ordinal)
            .Select(c => new CalcSubjectViewColumnDto(InputKind, c.ColumnName, c.EcrName, DataTypeOf(c.Role), true))
            .ToList();

        return new SourceStreamFromRolesDto(
            entity.DataSourceId,
            entity.Id,
            key.ColumnName,
            [key.ColumnName],
            start.ColumnName,
            start.ColumnName,
            modified,
            entity.ReadMethod == SourceReadMethod.Sql ? entity.SourceSql : null,
            viewColumns);
    }

    /// <summary>
    /// Накладає поля з ролей на наявну конфігурацію: джерело, ID, ключ, діапазон, дата, водяний знак, запит і колонки
    /// <c>Input</c> — з ролей; решта (код, методологія, проєкти, правила, розклад, колонки інших видів) — без змін.
    /// Публічний для тестів.
    /// </summary>
    /// <param name="current">Чинна конфігурація потоку.</param>
    /// <param name="roles">Поля з ролей.</param>
    public static CalcSubjectStreamDto Apply(CalcSubjectStreamDto current, SourceStreamFromRolesDto roles)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(roles);

        return current with
        {
            DataSourceId = roles.DataSourceId,
            SourceEntityId = roles.SourceEntityId,
            EventIdColumn = roles.EventIdColumn,
            KeyColumns = roles.KeyColumns,
            RangeColumn = roles.RangeColumn,
            DateColumn = roles.DateColumn,
            ModifiedColumn = roles.ModifiedColumn,
            Query = roles.Query,
            ViewColumns =
            [
                .. roles.ViewColumns,
                .. current.ViewColumns.Where(c => !string.Equals(c.Kind, InputKind, StringComparison.OrdinalIgnoreCase)),
            ],
        };
    }

    private static string DataTypeOf(SourceColumnRole role) => role switch
    {
        SourceColumnRole.Value => "Number",
        SourceColumnRole.End => "Date",
        _ => "Text",
    };

    private async Task<SourceEntity> FindAsync(int sourceEntityId, CancellationToken ct)
        => await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
           ?? throw new NotFoundException(
               ErrorCodes.SourceEntityNotFound,
               $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
               new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                   ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
               });
}
