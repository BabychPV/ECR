// src/Ecr.Application/Registries/GetRegistryEntryHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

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
    IRegistryHierarchyStore? hierarchy = null,
    IRegistryRowsQuery? rows = null)
{
    // ⚠ `groups` (PRMG) потрібен лише для запису, адресованого під кодом ГРУПИ типів дозволів (опція «unlisted» клієнта);
    // необов'язковий для тестів, що будують обробник руками, - контейнер підставляє його завжди.

    /// <summary>Право на читання довідників (`02-contracts.md` §9).</summary>
    public const string Permission = "Registry.View";

    /// <summary>Entries whose names one request may ask for.</summary>
    public const int MaxNames = 200;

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
        var (definition, viaDocument, viewProject) = await OpenAsync(registryCode, accessDocumentId, ct).ConfigureAwait(false);

        // ⛔ D01: the version BEFORE the entry and its values. A save that commits between the reads leaves the old version beside new
        // values, and the next save is refused; the other way round it would replace a change nobody has seen.
        string? version = null;
        if (viaDocument is null && rows is not null)
        {
            var slice = await rows.ReadRowsAsync([entryId], asOfUtc: null, ct).ConfigureAwait(false);
            version = slice.Versions.TryGetValue(entryId, out var start) ? Rows.RegistryRowVersion.Encode(start) : null;
        }

        var entry = await registries.FindEntryAsync(entryId, ct).ConfigureAwait(false);

        // PRMG: під кодом ГРУПИ типів дозволів запис віддається, коли його реєстр - у складі групи, а читач не має на цей
        // РЕАЛЬНИЙ реєстр заборони (S18). Усе інше - та сама «не знайдено», що й для чужого реєстру (без оракула існування).
        var entryDefinition = definition;
        if (entry is { IsDeleted: false } && entry.RegistryDefId != definition.Id
            && (await ReadableMembersAsync(definition, viaDocument, viewProject, ct).ConfigureAwait(false)).Contains(entry.RegistryDefId))
        {
            entryDefinition = await registries.FindDefinitionByIdAsync(entry.RegistryDefId, ct).ConfigureAwait(false) ?? definition;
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
            levelCode,
            version);
    }

    /// <summary>
    /// The names of several entries, closed ones too, in one read: what a cell shows when its entry is not in the list of the date.
    /// Same rights as <see cref="HandleAsync"/>. An entry that is not there, is deleted or belongs to a registry this reader may not
    /// see is left out: the answer does not say which of these it is.
    /// </summary>
    /// <param name="registryCode">Code of the registry (or of a group of permit types).</param>
    /// <param name="entryIds">Entries, at most <see cref="MaxNames"/>.</param>
    /// <param name="accessDocumentId">Document in which the names are shown; see <see cref="HandleAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="BusinessRuleException">More entries than one request may ask for: <c>ECR-REQ-0422</c>.</exception>
    public async Task<IReadOnlyList<RegistryEntryNameDto>> NamesAsync(
        string registryCode, IReadOnlyCollection<long> entryIds, long? accessDocumentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entryIds);

        var (definition, viaDocument, viewProject) = await OpenAsync(registryCode, accessDocumentId, ct).ConfigureAwait(false);
        if (entryIds.Count > MaxNames)
        {
            var max = MaxNames.ToString(CultureInfo.InvariantCulture);
            var count = entryIds.Count.ToString(CultureInfo.InvariantCulture);
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"{count} entries are asked for, at most {max} are allowed.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.registryRowsIdsTooMany",
                    ["max"] = max,
                    ["count"] = count,
                });
        }

        var found = (await registries.FindEntriesByIdsAsync(entryIds, ct).ConfigureAwait(false)).Where(e => !e.IsDeleted).ToList();
        var members = found.Exists(e => e.RegistryDefId != definition.Id)
            ? await ReadableMembersAsync(definition, viaDocument, viewProject, ct).ConfigureAwait(false)
            : new HashSet<int>();

        return
        [
            .. found
                .Where(e => e.RegistryDefId == definition.Id || members.Contains(e.RegistryDefId))
                .OrderBy(e => e.Id)
                .Select(e => new RegistryEntryNameDto(e.Id, e.Code, e.DisplayL10n, e.ValidFrom, e.ValidTo)),
        ];
    }

    /// <summary>The registry, if this reader may see its names; otherwise the refusal of a registry that is not there.</summary>
    private async Task<(RegistryDef Definition, Security.AccessProfile? ViaDocument, int? ViewProject)> OpenAsync(
        string registryCode, long? accessDocumentId, CancellationToken ct)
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

        return (definition, viaDocument, viewProject);
    }

    /// <summary>The registries of a group of permit types this reader may see; empty when the registry is not a group.</summary>
    private async Task<IReadOnlySet<int>> ReadableMembersAsync(
        RegistryDef definition, Security.AccessProfile? viaDocument, int? viewProject, CancellationToken ct)
    {
        if (groups is null || !Permits.Groups.PermitGroupRegistryGuard.IsGroupRegistry(definition.Code)
            || currentUser.UserId is not { } readerId)
        {
            return new HashSet<int>();
        }

        await groups.EnsureFreshAsync(ct).ConfigureAwait(false);
        var profile = viaDocument ?? await access.BuildProfileAsync(readerId, ct).ConfigureAwait(false);

        return groups.MemberRegistryIds(definition.Id)
            .Where(id => Permits.Groups.LookupTargetMatcher.ShowsMember(profile, id, viewProject)).ToHashSet();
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
