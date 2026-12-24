using Ecr.Application.Localization;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Validation;

/// <summary>
/// D-PS: обов'язкове поле шапки (<c>HeaderFieldDef.IsRequired</c>) мусить бути заповнене до подання.
/// Єдине місце правила для <c>SubmitSheetHandler</c> (відмова) і <c>ValidateDocumentHandler</c> («Перевірити»).
/// </summary>
/// <remarks>
/// ⚠ Лише коди й підписи порожніх полів, жодного значення шапки. Видимості (Column/Table) у шапки немає, тому
/// <see cref="HiddenValidationIssues.CanSee"/> пропускає це повідомлення читачеві будь-якого доступу.
/// </remarks>
public static class RequiredHeaderCheck
{
    /// <summary>Ключ каталогу відмови.</summary>
    public const string MessageKey = "err.ECR-HDR-0422.requiredAtSubmit";

    /// <summary>Запасний текст — той самий, що рядок <c>en</c> у <c>09-seed.sql</c>.</summary>
    public const string FallbackText =
        "The sheet cannot be submitted: required header field(s) are empty: {headerFieldCodes}. Fill them in the document header and submit again.";

    /// <summary>Живі обов'язкові поля шапки; порожній список — значень читати не треба.</summary>
    public static List<HeaderFieldDef> RequiredFields(IEnumerable<HeaderFieldDef> fields)
        => [.. fields.Where(f => !f.IsDeleted && f.IsRequired)];

    /// <summary>Required fields without a value, in the order of the header.</summary>
    public static List<HeaderFieldDef> EmptyFields(
        IReadOnlyList<HeaderFieldDef> required, IReadOnlyDictionary<int, DocumentHeaderValueData> values)
        => [.. required
            .Where(f => !values.TryGetValue(f.Id, out var value) || IsBlank(value))
            .OrderBy(f => f.Ordinal).ThenBy(f => f.Code, StringComparer.Ordinal)];

    /// <summary>The fields by code, for the <c>headerFieldCodes</c> parameter.</summary>
    public static string Codes(IEnumerable<HeaderFieldDef> fields) => string.Join(", ", fields.Select(f => f.Code));

    /// <summary>The fields by their labels, in every language the labels have; a field without a label by its code.</summary>
    public static LocalizedText Names(IReadOnlyList<HeaderFieldDef> fields)
        => MessageNames.Compose(
            fields.Select(f => f.LabelL10n),
            language => string.Join(", ", fields.Select(f => MessageNames.Text(f.LabelL10n, language, f.Code))));

    /// <summary>The finding of a check: one error of the document with all the empty fields.</summary>
    public static ValidationMessage ToMessage(IReadOnlyList<HeaderFieldDef> empty)
    {
        var parameters = MessageNames.Store(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["headerFieldCodes"] = Codes(empty) },
            MessageNames.HeaderFieldNames,
            Names(empty));
        return new ValidationMessage(
            ValidationSeverity.Error,
            ErrorCodes.HeaderValueInvalid,
            FallbackText.Replace("{headerFieldCodes}", parameters[MessageNames.HeaderFieldNames], StringComparison.Ordinal),
            TableDefId: 0,
            RowKey: null,
            ColumnCode: null,
            BlocksSave: false,
            MessageKey: MessageKey,
            Params: parameters);
    }

    /// <summary>Чи це повідомлення шапки (не належить таблиці, а не знеособлене зауваження).</summary>
    public static bool IsHeaderMessage(ValidationMessage message)
        => message.TableDefId == 0 && message.RuleCode == ErrorCodes.HeaderValueInvalid;

    private static bool IsBlank(DocumentHeaderValueData value)
        => value.IsEmpty || (value.ValueString is { } text && string.IsNullOrWhiteSpace(text));
}
