// src/Ecr.Application/Registries/GetRegistryEntryHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries;

/// <summary>
/// Один запис довідника цілком — для форми правки (X-03, R-04, четвертий
/// раунд UX).
/// </summary>
/// <remarks>
/// ⛔ Перелік записів (<see cref="GetRegistryEntriesHandler"/>) віддає назву
/// ОДНІЄЮ мовою і без значень полів — він для списків вибору, де більше не
/// треба. Форма правки будувалася саме з нього: підставляла назву під
/// <c>en</c>, поля лишала порожніми, і збереження перезаписувало переклади
/// назви однією мовою. Тут — усі мови назви й усі значення полів запису.
///
/// ⚠ Значення — РЯДКАМИ в інваріантному форматі, тим самим, який приймає
/// <see cref="UpsertRegistryEntryHandler"/> (форма редагує поля текстом):
/// число — без роздільників розрядів і без хвоста нулів, дата — ISO
/// <c>yyyy-MM-dd</c>, логічне — <c>true</c>/<c>false</c>, посилання й
/// одиниця — ідентифікатор.
/// </remarks>
public sealed class GetRegistryEntryHandler(
    IRegistryStore registries,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    Permits.Groups.IPermitGroupResolver? groups = null,
    IRegistryHierarchyStore? hierarchy = null)
{
    // ⚠ `groups` (PRMG) потрібен лише для запису, адресованого під кодом ГРУПИ типів дозволів (опція «unlisted» клієнта);
    // необов'язковий для тестів, що будують обробник руками, - контейнер підставляє його завжди.

    /// <summary>Право на читання довідників (`02-contracts.md` §9).</summary>
    public const string Permission = "Registry.View";

    /// <summary>Читає запис.</summary>
    /// <param name="registryCode">Код довідника.</param>
    /// <param name="entryId">Запис.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="accessDocumentId">
    /// P-1201-VERIFY-LIVE: документ, у якому показується назва запису (закритий запис комірки чи шапки): достатньо
    /// <c>Registry.View</c> ролі на його проєкт. ⛔ Тоді без значень полів — перегляду довідників роль на проєкт не дає (P48).
    /// </param>
    /// <exception cref="NotFoundException">
    /// Довідника немає, запису немає, запис видалено або він належить іншому
    /// довіднику — <c>ECR-REG-0404</c>.
    /// </exception>
    public async Task<RegistryEntryDetailDto> HandleAsync(
        string registryCode, long entryId, CancellationToken ct, long? accessDocumentId = null)
    {
        Security.AccessProfile? viaDocument = null;
        int? viewProject = null;
        try
        {
            await RegistryAccess
                .RequireAsync(access, currentUser, Permission, GrantLevel.Read, new RegistryLookup(registries, registryCode), ct)
                .ConfigureAwait(false);
        }
        catch (AccessDeniedException) when (accessDocumentId is not null)
        {
            (viaDocument, viewProject) = await GetRegistryEntriesHandler
                .ScopedViewerAsync(access, currentUser, accessDocumentId.Value, ct).ConfigureAwait(false);
            if (viaDocument is null)
            {
                throw;
            }

            await Documents.DocumentVisibility.RequireVisibleAsync(access, viaDocument, accessDocumentId.Value, ct).ConfigureAwait(false);
        }

        var definition = await registries.FindDefinitionAsync(registryCode, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-REG-0404",
                $"Довідника «{registryCode}» не існує.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REG-0404.registry", ["registryCode"] = registryCode });

        // Без View у проєкті документа чи під забороною - як неіснуючий довідник (те саме, що в піцкері).
        if (viaDocument is not null && !Permits.Groups.LookupTargetMatcher.MayChoose(viaDocument, definition.Id, viewProject))
        {
            throw RegistryAccess.NotFound(registryCode);
        }

        var entry = await registries.FindEntryAsync(entryId, ct).ConfigureAwait(false);

        // PRMG: під кодом ГРУПИ типів дозволів запис віддається, коли його реєстр - у складі групи, а читач не має на цей
        // РЕАЛЬНИЙ реєстр заборони (S18). Усе інше - та сама «не знайдено», що й для чужого реєстру (без оракула існування).
        var entryDefinition = definition;
        if (entry is { IsDeleted: false } && entry.RegistryDefId != definition.Id
            && groups is not null && Permits.Groups.PermitGroupRegistryGuard.IsGroupRegistry(definition.Code)
            && currentUser.UserId is { } readerId)
        {
            await groups.EnsureFreshAsync(ct).ConfigureAwait(false);
            var profile = await access.BuildProfileAsync(readerId, ct).ConfigureAwait(false);
            if (groups.MemberRegistryIds(definition.Id).Contains(entry.RegistryDefId)
                && !RegistryAccess.IsDeniedIn(profile, entry.RegistryDefId, viewProject))
            {
                entryDefinition = await registries.FindDefinitionByIdAsync(entry.RegistryDefId, ct).ConfigureAwait(false) ?? definition;
            }
        }

        // ⚠ Запис чужого довідника — «не знайдено», а не відповідь: адреса
        // несе код довідника, і збіг самого Id нічого не означає.
        if (entry is null || entry.IsDeleted || entry.RegistryDefId != entryDefinition.Id)
        {
            throw new NotFoundException(
                "ECR-REG-0404",
                $"Запису довідника {entryId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0404.registryEntry",
                    ["entryId"] = entryId.ToString(CultureInfo.InvariantCulture),
                });
        }

        var fields = entryDefinition.Fields.ToDictionary(f => f.Id);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);

        IReadOnlyList<RegistryValue> stored = viaDocument is null
            ? await registries.ListValuesAsync(entry.Id, ct).ConfigureAwait(false)
            : [];
        foreach (var value in stored)
        {
            // ⚠ Значення поля, якого в описі вже немає, не віддається: форма
            // однаково не має для нього поля, а сервер відхилив би його як
            // невідоме при збереженні.
            if (fields.TryGetValue(value.RegistryFieldDefId, out var field))
            {
                values[field.Code] = Text(value, field.DataType);
            }
        }

        string? levelCode = null;
        if (entry.LevelId is { } levelId && hierarchy is not null)
        {
            levelCode = (await hierarchy.ListLevelsAsync(entryDefinition.Id, ct).ConfigureAwait(false))
                .FirstOrDefault(l => l.Id == levelId)?.Code;
        }

        return new RegistryEntryDetailDto(
            entry.Id,
            entry.Code,
            entry.DisplayL10n,
            entry.ParentEntryId,
            entry.ValidFrom,
            entry.ValidTo,
            values,
            levelCode);
    }

    /// <summary>Значення поля текстом у форматі, який приймає запис.</summary>
    internal static string? Text(RegistryValue value, CellDataType dataType) => dataType switch
    {
        CellDataType.String => value.ValueString,

        // ⚠ `0.#…#`, а не `G29`: той переходить на експоненту для малих чисел
        // (`1E-06`), а стовпець у базі зберігає хвіст нулів масштабу
        // (`12.5000000000`) — обидва форми людина в полі читала б як інше число.
        CellDataType.Int or CellDataType.Decimal =>
            value.ValueNumeric?.ToString("0.############################", CultureInfo.InvariantCulture),
        CellDataType.Bool => value.ValueBool switch
        {
            true => "true",
            false => "false",
            null => null,
        },
        CellDataType.Date => value.ValueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        CellDataType.Lookup => value.ValueRefEntryId?.ToString(CultureInfo.InvariantCulture),
        CellDataType.Unit => value.ValueUnitId?.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };
}
