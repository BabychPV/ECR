// src/Ecr.Application/Permits/PermitFurtherFields.cs
using System.Globalization;
using Ecr.Application.Permits.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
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
            f.Code, PermitTypeReader.Copy(f.NameL10n.Values), f.DataType.ToString(), f.IsRequired || f.IsKey, Text(f, values.GetValueOrDefault(f.Id))))];

    /// <summary>
    /// Adds what the request says about these fields to the values to write. Checked before any writing: a code the type doesn't have,
    /// a text that isn't a value of the field, a required field that would stay empty.
    /// </summary>
    /// <param name="header">Header registry of the type.</param>
    /// <param name="requested">Texts by code; a field that isn't named keeps its value.</param>
    /// <param name="stored">Values the permit has, or the ones a new permit takes over; by field id.</param>
    /// <param name="takeOver"><c>true</c> - stored values belong to another permit and are written as well (renewal).</param>
    /// <param name="values">Values to write by field code; the method adds to them.</param>
    /// <exception cref="Errors.BusinessRuleException"><c>ECR-PRM-0422</c>: fieldUnknown, fieldValueInvalid, fieldsRequired.</exception>
    internal static void AddTo(
        RegistryDef header, IReadOnlyDictionary<string, string?>? requested, IReadOnlyDictionary<int, RegistryRowValue> stored, bool takeOver,
        Dictionary<string, object?> values)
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
            if (!named)
            {
                text = Text(field, stored.GetValueOrDefault(field.Id));
            }

            if (string.IsNullOrWhiteSpace(text) && (field.IsRequired || field.IsKey))
            {
                missing.Add(field.Code);
            }

            // An empty value of a new permit isn't written: there is nothing to clear.
            if (named ? text is not null || stored.ContainsKey(field.Id) : takeOver && text is not null)
            {
                values[field.Code] = text is null ? null : Parse(field, text);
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

    private static object Parse(RegistryFieldDef field, string text)
    {
        switch (field.DataType)
        {
            case CellDataType.String:
                return text;
            case CellDataType.Int or CellDataType.Decimal
                when decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
                     && (field.DataType == CellDataType.Decimal || number == decimal.Truncate(number)):
                return number;
            case CellDataType.Date when DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                return date;
            case CellDataType.Bool when text is "true" or "false":
                return text == "true";
            default:
                throw PermitErrors.FieldValueInvalid(field.Code, field.DataType.ToString());
        }
    }
}
