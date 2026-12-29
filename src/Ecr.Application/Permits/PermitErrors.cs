// src/Ecr.Application/Permits/PermitErrors.cs
using Ecr.Domain.ValueObjects;
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Permits;

/// <summary>Відмови екземплярів дозволів (<c>ECR-PRM-*</c>, Permits PM-04).</summary>
/// <remarks>
/// ⚠ Ключ каталогу - повним літералом у точці створення винятку: сторож <c>ErrorTitleCatalogTests</c> звіряє з сідом саме
/// літерали.
/// </remarks>
internal static class PermitErrors
{
    /// <summary><c>404 ECR-PRM-0404 permit</c>: дозволу немає (або заборона на реєстр його шапки).</summary>
    /// <param name="permitId">Ідентифікатор з запиту.</param>
    internal static NotFoundException NotFound(long permitId)
        => new(
            ErrorCodes.PermitTypeNotFound,
            $"Дозволу {permitId} не існує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0404.permit",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary><c>422 ECR-PRM-0422 statusUnknown</c>: фільтр за станом, якого немає.</summary>
    /// <param name="status">Стан з запиту.</param>
    internal static BusinessRuleException StatusUnknown(string status)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Стану «{status}» немає: Draft, Active або Expired.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.statusUnknown",
                ["status"] = status,
            });

    /// <summary><c>422 ECR-PRM-0422 cursorInvalid</c>: курсор не з цього переліку.</summary>
    internal static BusinessRuleException CursorInvalid()
        => new(
            ErrorCodes.PermitTypeInvalid,
            "Курсор переліку дозволів не розібрано.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-0422.cursorInvalid" });

    /// <summary><c>422 ECR-PRM-0422 validityOrder</c>: кінець не пізніший за початок.</summary>
    /// <param name="from">Початок.</param>
    /// <param name="to">Кінець.</param>
    internal static BusinessRuleException ValidityOrder(DateOnly from, DateOnly to)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Дозвіл має закінчуватися після початку: {from:yyyy-MM-dd} — {to:yyyy-MM-dd}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.validityOrder",
                ["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["to"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            });

    /// <summary><c>422 ECR-PRM-0422 numberRequired</c>.</summary>
    internal static BusinessRuleException NumberRequired()
        => new(
            ErrorCodes.PermitTypeInvalid,
            "Номер дозволу обов'язковий.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-0422.numberRequired" });

    /// <summary><c>422 ECR-PRM-0422 headerRoleMissing</c>: no header field has the role the value must be written to.</summary>
    /// <param name="registryCode">Header registry of the type.</param>
    /// <param name="role">Role (<see cref="PermitFieldRoles"/>).</param>
    internal static BusinessRuleException HeaderRoleMissing(string registryCode, string role)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Permit header {registryCode} has no field with role {role}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.headerRoleMissing",
                ["registryCode"] = registryCode,
                ["role"] = role,
            });

    /// <summary><c>422 ECR-PRM-0422 fieldUnknown</c>: the type has no such field, or the field has a place of its own in the request.</summary>
    /// <param name="code">Code from the request.</param>
    internal static BusinessRuleException FieldUnknown(string code)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"The permit type has no further header field {code}.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-0422.fieldUnknown", ["item"] = code });

    /// <summary><c>422 ECR-PRM-0422 fieldValueInvalid</c>: the text isn't a value of the data type of the field.</summary>
    /// <param name="field">Name of the field, with its code.</param>
    internal static BusinessRuleException FieldValueInvalid(string field)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"The value of header field {field} doesn't fit its data type.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-0422.fieldValueInvalid", ["item"] = field });

    /// <summary><c>422 ECR-PRM-0422 fieldNumberTooLong</c>: the number has more digits than are stored; it is refused, not rounded.</summary>
    /// <param name="field">Name of the field, with its code.</param>
    internal static BusinessRuleException FieldNumberTooLong(string field)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"The number in header field {field} has too many digits.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.fieldNumberTooLong",
                ["item"] = field,
                ["before"] = Digits(Domain.Entities.Dictionaries.RegistryValue.MaxIntegerDigits),
                ["after"] = Digits(Domain.Entities.Dictionaries.RegistryValue.MaxDecimals),
                ["total"] = Digits(Domain.Entities.Dictionaries.RegistryValue.MaxDigits),
            });

    private static string Digits(int count) => count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary><c>422 ECR-PRM-0422 fieldsRequired</c>: required header fields would stay empty.</summary>
    /// <param name="fields">Names of the fields, with their codes.</param>
    internal static BusinessRuleException FieldsRequired(IReadOnlyCollection<string> fields)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Required header fields are empty: {string.Join(", ", fields)}.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-0422.fieldsRequired", ["fields"] = string.Join(", ", fields) });

    /// <summary><c>422 ECR-PRM-0422 numberTooLong</c>.</summary>
    /// <param name="max">Найбільша довжина.</param>
    internal static BusinessRuleException NumberTooLong(int max)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Номер дозволу довший за {max} символів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.numberTooLong",
                ["max"] = max.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary><c>422 ECR-PRM-0422 locationTooLong</c>.</summary>
    /// <param name="max">Найбільша довжина.</param>
    internal static BusinessRuleException LocationTooLong(int max)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Розташування довше за {max} символів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.locationTooLong",
                ["max"] = max.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary><c>422 ECR-PRM-0422 typeNotPublished</c>: дозвіл заводять лише за опублікованим типом.</summary>
    /// <param name="typeCode">Код типу.</param>
    internal static BusinessRuleException TypeNotPublished(string typeCode)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Тип дозволу «{typeCode}» ще не опублікований: дозвіл за ним завести не можна.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.typeNotPublished",
                ["typeCode"] = typeCode,
            });

    /// <summary><c>409 ECR-PRM-4096 changed</c>: токен дозволу чужий.</summary>
    /// <param name="permitId">Дозвіл.</param>
    /// <param name="number">Number of the permit: the person knows it by this, not by the identifier.</param>
    /// <param name="rowVersion">Актуальний токен.</param>
    internal static ConcurrencyConflictException Changed(long permitId, string number, string rowVersion)
        => new(
            ErrorCodes.PermitStateConflict,
            $"The permit {permitId} was changed after it was read.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4096.changed",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
                ["rowVersion"] = rowVersion,
            });

    /// <summary><c>409 ECR-PRM-4096 notEditable</c>: закінчений дозвіл не змінюється.</summary>
    /// <param name="permitId">Дозвіл.</param>
    /// <param name="number">Number of the permit: the person knows it by this, not by the identifier.</param>
    internal static ConcurrencyConflictException NotEditable(long permitId, string number)
        => new(
            ErrorCodes.PermitStateConflict,
            $"The permit {permitId} has expired and is not changed.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4096.notEditable",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
            });

    /// <summary><c>409 ECR-PRM-4096 notDraft</c>: дія лише для чернетки.</summary>
    /// <param name="permitId">Дозвіл.</param>
    /// <param name="number">Number of the permit: the person knows it by this, not by the identifier.</param>
    /// <param name="status">Стан дозволу.</param>
    internal static ConcurrencyConflictException NotDraft(long permitId, string number, string status)
        => new(
            ErrorCodes.PermitStateConflict,
            $"The permit {permitId} is {status}: only possible for a draft.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4096.notDraft",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
                ["status"] = status,
            });

    /// <summary><c>409 ECR-PRM-4096 notActive</c>: дія лише для чинного дозволу.</summary>
    /// <param name="permitId">Дозвіл.</param>
    /// <param name="number">Number of the permit: the person knows it by this, not by the identifier.</param>
    /// <param name="status">Стан дозволу.</param>
    internal static ConcurrencyConflictException NotActive(long permitId, string number, string status)
        => new(
            ErrorCodes.PermitStateConflict,
            $"The permit {permitId} is {status}: only possible for an active one.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4096.notActive",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
                ["status"] = status,
            });

    /// <summary><c>409 ECR-PRM-4096 notRenewable</c>: чернетку не поновлюють.</summary>
    /// <param name="permitId">Дозвіл.</param>
    /// <param name="number">Number of the permit: the person knows it by this, not by the identifier.</param>
    internal static ConcurrencyConflictException NotRenewable(long permitId, string number)
        => new(
            ErrorCodes.PermitStateConflict,
            $"The permit {permitId} is a draft: only an active or expired permit is renewed.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4096.notRenewable",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
            });

    /// <summary><c>409 ECR-PRM-4092 overlap</c>: чинний дозвіл того самого номера перетинає вікно.</summary>
    /// <param name="permitId">Дозвіл, який активують чи змінюють.</param>
    /// <param name="otherId">Чинний дозвіл, з яким перетин.</param>
    /// <param name="number">Номер.</param>
    internal static ConcurrencyConflictException Overlap(long permitId, long otherId, string number)
        => new(
            ErrorCodes.PermitOverlap,
            $"Дозвіл «{number}» ({permitId}) перетинається з чинним дозволом {otherId} того самого номера.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4092.overlap",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["otherId"] = otherId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
            });

    /// <summary><c>422 ECR-PRM-0422 renewRowInvalid</c>: рядок старого дозволу не лягає в нову чернетку.</summary>
    /// <param name="tableCode">Таблиця.</param>
    /// <param name="rowCode">Код рядка старого дозволу.</param>
    /// <param name="reasonKey">Ключ причини з писача реєстру.</param>
    /// <param name="tableName">Name of the table with its code.</param>
    internal static BusinessRuleException RenewRowInvalid(string tableCode, string rowCode, string reasonKey, LocalizedText tableName)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Рядок «{rowCode}» таблиці «{tableCode}» не скопіювався в нову чернетку: {reasonKey}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.renewRowInvalid",
                ["tableCode"] = tableCode,
                ["tableName"] = tableName,
                ["rowCode"] = rowCode,
                ["reason"] = reasonKey,
            });

    /// <summary><c>422 ECR-PRM-0422 endReasonTooShort</c>.</summary>
    /// <param name="min">Найменша довжина.</param>
    internal static BusinessRuleException EndReasonTooShort(int min)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Причина дострокового завершення має містити щонайменше {min} символів.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.endReasonTooShort",
                ["min"] = min.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary><c>422 ECR-PRM-0422 endDateOutOfRange</c>: дата завершення поза вікном дозволу.</summary>
    /// <param name="endDate">Дата з запиту.</param>
    /// <param name="from">Початок дозволу.</param>
    /// <param name="to">Теперішній кінець дозволу.</param>
    internal static BusinessRuleException EndDateOutOfRange(DateOnly endDate, DateOnly from, DateOnly? to)
        => new(
            ErrorCodes.PermitTypeInvalid,
            $"Дата завершення {endDate:yyyy-MM-dd} має бути пізніше за початок {from:yyyy-MM-dd} і не пізніше за теперішній кінець.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-0422.endDateOutOfRange",
                ["endDate"] = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["to"] = to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—",
            });

    /// <summary><c>409 ECR-PRM-4096 inUse</c>: на дозвіл чи його рядки посилаються ззовні.</summary>
    /// <param name="permitId">Дозвіл.</param>
    /// <param name="number">Number of the permit: the person knows it by this, not by the identifier.</param>
    /// <param name="count">Скільки посилань.</param>
    internal static ConcurrencyConflictException InUse(long permitId, string number, int count)
        => new(
            ErrorCodes.PermitStateConflict,
            $"The permit {permitId} or its rows are referenced ({count}): it is not deleted.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4096.inUse",
                ["id"] = permitId.ToString(CultureInfo.InvariantCulture),
                ["number"] = number,
                ["count"] = count.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary><c>409 ECR-PRM-4095 number</c>: за типом уже є дозвіл із цим номером і початком.</summary>
    /// <param name="typeCode">Код типу.</param>
    /// <param name="number">Номер.</param>
    /// <param name="validFrom">Початок чинності.</param>
    /// <param name="existingId">Дозвіл, який уже є.</param>
    internal static ConcurrencyConflictException Duplicate(string typeCode, string number, DateOnly validFrom, long existingId)
        => new(
            ErrorCodes.PermitDuplicate,
            $"Дозвіл «{number}» типу «{typeCode}» з початком {validFrom:yyyy-MM-dd} уже існує (Id {existingId}).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRM-4095.number",
                ["typeCode"] = typeCode,
                ["number"] = number,
                ["validFrom"] = validFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["id"] = existingId.ToString(CultureInfo.InvariantCulture),
            });
}
