// src/Ecr.Application/Permits/PermitFurtherFields.cs
using System.Globalization;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Enums;

namespace Ecr.Application.Permits;

/// <summary>
/// Header fields of a permit without a header role (integ-permit-header-further-fields): read and written by what the type says
/// about them - name, data type, required. No code and no meaning of a field is known here.
/// </summary>
internal static class PermitFurtherFields
{
    private const string DateFormat = "yyyy-MM-dd";

    /// <summary>The fields, in the order of the type.</summary>
    /// <param name="header">Header registry of the type.</param>
    internal static IReadOnlyList<RegistryFieldDef> Of(RegistryDef header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return [.. header.Fields
            .Where(f => f.RelationKind != RegistryRelationKind.Composition && (f.SystemRole is null || !PermitFieldRoles.All.Contains(f.SystemRole)))
            .OrderBy(f => f.Ordinal).ThenBy(f => f.Id)];
    }

    /// <summary>The fields with the values of a permit.</summary>
    /// <param name="header">Header registry of the type.</param>
    /// <param name="values">Stored values by field id.</param>
    internal static IReadOnlyList<PermitHeaderFieldDto> Dtos(RegistryDef header, IReadOnlyDictionary<int, RegistryRowValue> values)
        => [.. Of(header).Select(f => new PermitHeaderFieldDto(
            f.Code, PermitTypeReader.Copy(f.NameL10n.Values), f.DataType.ToString(), f.IsRequired || f.IsKey, Text(f, values.GetValueOrDefault(f.Id)),
            f.IsRetired))];

    /// <summary>
    /// Adds what the request says about these fields to the values to write. Checked before any writing: a code the type doesn't have,
    /// a text that isn't a value of the field, a required field that would stay empty.
    /// </summary>
    /// <param name="header">Header registry of the type.</param>
    /// <param name="requested">Texts by code; a field that isn't named keeps its value.</param>
    /// <param name="stored">Values the permit has, or the ones a new permit takes over; by field id.</param>
    /// <param name="takeOver"><c>true</c> - stored values belong to another permit and are written as well (renewal).</param>
    /// <param name="values">Values to write by field code; the method adds to them.</param>
    /// <param name="language">Language of the user: refusals name a field the way the form does.</param>
    /// <exception cref="Errors.BusinessRuleException"><c>ECR-PRM-0422</c>: fieldUnknown, fieldValueInvalid, fieldNumberTooLong, fieldsRequired.</exception>
    internal static void AddTo(
        RegistryDef header, IReadOnlyDictionary<string, string?>? requested, IReadOnlyDictionary<int, RegistryRowValue> stored, bool takeOver,
        Dictionary<string, object?> values, string language)
    {
        var fields = Of(header);
        var asked = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (code, text) in requested ?? new Dictionary<string, string?>())
        {
            var field = fields.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.Ordinal)) ?? throw PermitErrors.FieldUnknown(code);
            asked[field.Code] = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        var missing = new List<string>();
        foreach (var field in fields)
        {
            var named = asked.TryGetValue(field.Code, out var text);

            // A retired field is not carried into the new permit, the same as in the table rows: new entries don't have it. A
            // value the request names is still passed on, and the writer refuses it in words.
            if (takeOver && field.IsRetired && !named)
            {
                continue;
            }

            if (!named)
            {
                text = Text(field, stored.GetValueOrDefault(field.Id));
            }

            if (string.IsNullOrWhiteSpace(text) && (field.IsRequired || field.IsKey))
            {
                missing.Add(Name(field, language));
            }

            // An empty value of a new permit isn't written: there is nothing to clear.
            if (named ? text is not null || stored.ContainsKey(field.Id) : takeOver && text is not null)
            {
                values[field.Code] = text is null ? null : Parse(field, text, language);
            }
        }

        if (missing.Count > 0)
        {
            throw PermitErrors.FieldsRequired(missing);
        }
    }

    private static string? Text(RegistryFieldDef field, RegistryRowValue? value)
        => value is null ? null : field.DataType switch
        {
            CellDataType.String => value.Text,
            CellDataType.Int or CellDataType.Decimal => value.Numeric?.ToString("0.################", CultureInfo.InvariantCulture),
            CellDataType.Date => value.Date?.ToString(DateFormat, CultureInfo.InvariantCulture),
            CellDataType.Bool => value.Bool switch { true => "true", false => "false", null => null },
            _ => null,
        };

    /// <summary>Refuses while a required field of the permit is empty; nothing is changed.</summary>
    /// <param name="header">Header registry of the type.</param>
    /// <param name="stored">Values the permit has, by field id.</param>
    /// <param name="language">Language of the user.</param>
    /// <exception cref="Errors.BusinessRuleException"><c>ECR-PRM-0422 fieldsRequired</c>.</exception>
    internal static void RequireFilled(RegistryDef header, IReadOnlyDictionary<int, RegistryRowValue> stored, string language)
        => AddTo(header, requested: null, stored, takeOver: false, new Dictionary<string, object?>(), language);

    /// <summary>The name people see, with the code after it when it is another text.</summary>
    private static string Name(RegistryFieldDef field, string language)
        => field.NameL10n.Get(language) is { Length: > 0 } name && !string.Equals(name, field.Code, StringComparison.Ordinal)
            ? $"{name} ({field.Code})"
            : field.Code;

    private static object Parse(RegistryFieldDef field, string text, string language)
    {
        switch (field.DataType)
        {
            case CellDataType.String:
                return text;
            case CellDataType.Int or CellDataType.Decimal when Digits(text) is (var whole, var fraction) && (field.DataType == CellDataType.Decimal || fraction == 0):
                // Counted in the text: decimal.Parse itself drops digits beyond the 28th without a word.
                return whole <= RegistryValue.MaxIntegerDigits && fraction <= RegistryValue.MaxDecimals && whole + fraction <= RegistryValue.MaxDigits
                    ? decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
                    : throw PermitErrors.FieldNumberTooLong(Name(field, language));
            case CellDataType.Date when DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                return date;
            case CellDataType.Bool when text is "true" or "false":
                return text == "true";
            default:
                throw PermitErrors.FieldValueInvalid(Name(field, language));
        }
    }

    /// <summary>Digits before and after the point, without zeros that say nothing; <c>null</c> - the text isn't a number with a decimal point.</summary>
    private static (int Whole, int Fraction)? Digits(string text)
    {
        var parts = (text[0] is '+' or '-' ? text[1..] : text).Split('.');
        return parts.Length > 2 || !Array.TrueForAll(parts, p => p.All(char.IsAsciiDigit)) || Array.TrueForAll(parts, p => p.Length == 0)
            ? null
            : (parts[0].TrimStart('0').Length, parts.Length == 1 ? 0 : parts[1].TrimEnd('0').Length);
    }
}
