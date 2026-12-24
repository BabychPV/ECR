// src/Ecr.Application/Permits/PermitHeaderFields.cs
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Permits;

/// <summary>
/// Фіксовані поля шапки дозволу і правила іменування реєстрів типу (Permits, PM-03).
/// </summary>
/// <remarks>
/// ⚠ Поле <c>Location</c> — текст, а не посилання на довідник <c>Locations</c>: такого довідника в сіді немає
/// (розташування в джерелах — рядки EN/RU), а вигаданий код зламав би публікацію типу на чистій базі.
/// </remarks>
public static class PermitHeaderFields
{
    /// <summary>Код поля композиції в таблицях: посилання на дозвіл-батька.</summary>
    public const string PermitFieldCode = "PERMIT";

    /// <summary>Код первинного ключа шапки й таблиць.</summary>
    public const string PrimaryKeyCode = "PK";

    /// <summary>Група прапорців звітних форм.</summary>
    public const string ReportingGroup = "Reporting_forms";

    /// <summary>
    /// What the system CREATES the header of a new type with: the role of a field and its first definition. The codes here are
    /// for creation only: afterwards a field is found by role (<see cref="PermitHeaderRoles"/>), so a type may have any codes.
    /// </summary>
    private static readonly IReadOnlyList<(string Role, PermitTypeColumnDto Field)> Defaults =
    [
        (PermitFieldRoles.Number, Field("Permit_Number", "Permit number", "Номер разрешения", "String", required: true, key: true, 1)),
        (PermitFieldRoles.Location, Field("Location", "Location", "Расположение", "String", required: false, key: false, 2)),
        (PermitFieldRoles.IssueDate, Field("Issue_Date", "Issue date", "Дата выдачи", "Date", required: false, key: false, 3)),
        (PermitFieldRoles.ActualEnd, Field("Actual_End_Date", "Actual end date", "Фактическая дата окончания", "Date", required: false, key: false, 4)),
        (PermitFieldRoles.Form300, Field("Form_300", "Reported in form 300", "Входит в форму 300", "Bool", false, false, 5, ReportingGroup)),
        (PermitFieldRoles.Form301, Field("Form_301", "Reported in form 301", "Входит в форму 301", "Bool", false, false, 6, ReportingGroup)),
        (PermitFieldRoles.Form302, Field("Form_302", "Reported in form 302", "Входит в форму 302", "Bool", false, false, 7, ReportingGroup)),
        (PermitFieldRoles.Tox, Field("TOx", "Reported in TOx", "Входит в TOx", "Bool", false, false, 8, ReportingGroup)),
    ];

    /// <summary>The header a new type starts with.</summary>
    public static IReadOnlyList<PermitTypeColumnDto> Initial { get; } = [.. Defaults.Select(d => d.Field with { SystemRole = d.Role })];

    /// <summary>The roles of a header, in the order they are shown.</summary>
    /// <param name="published">Header registry; <c>null</c> or without fields - the type is not published yet.</param>
    public static IReadOnlyList<PermitHeaderRoleDto> Roles(RegistryDef? published)
    {
        var held = published is null ? null : PermitHeaderRoles.Of(published);
        return
        [
            .. Defaults.Select(d => new PermitHeaderRoleDto(
                d.Role, d.Field.DataType, PermitFieldRoles.Required.Contains(d.Role), d.Field.Group == ReportingGroup, held?.Find(d.Role)?.Code)),
        ];
    }

    /// <summary>
    /// Gives a role back to a field with a creation code: all of them when the header has none at all (a type or a package from before
    /// the roles), otherwise only the required ones. An optional role that is missing beside others was taken away by a person.
    /// A header from before the roles that lacks a required field altogether gets the field too, as every publication used to do.
    /// </summary>
    /// <param name="fields">Header fields.</param>
    internal static IReadOnlyList<PermitTypeColumnDto> WithMissingRoles(IReadOnlyList<PermitTypeColumnDto> fields)
    {
        var held = fields.Select(f => f.SystemRole).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var all = !Defaults.Any(d => held.Contains(d.Role));
        var missing = Defaults
            .Where(d => !held.Contains(d.Role) && (all || PermitFieldRoles.Required.Contains(d.Role)))
            .ToList();
        if (missing.Count == 0)
        {
            return fields;
        }

        var result = fields.Select(f => f.SystemRole is null
                                        && missing.Find(d => string.Equals(d.Field.Code, f.Code, StringComparison.OrdinalIgnoreCase)
                                                             && string.Equals(d.Field.DataType, f.DataType, StringComparison.Ordinal)) is { Role: { } role }
            ? f with { SystemRole = role }
            : f).ToList();

        // Only a header the system created (some role found its field): in any other the person chooses, a second field would split the values.
        if (all && result.Exists(f => f.SystemRole is not null))
        {
            result.AddRange(Defaults
                .Where(d => PermitFieldRoles.Required.Contains(d.Role)
                            && !result.Exists(f => f.SystemRole == d.Role || string.Equals(f.Code, d.Field.Code, StringComparison.OrdinalIgnoreCase)))
                .Select(d => d.Field with { SystemRole = d.Role, Key = false, Required = false, Order = result.Max(f => f.Order) + 1 })
                .ToList());
        }

        return result;
    }

    /// <summary>Код реєстру шапки типу.</summary>
    /// <param name="typeCode">Код типу.</param>
    public static string HeaderRegistryCode(string typeCode) => "PRM_" + typeCode;

    /// <summary>Код реєстру таблиці типу.</summary>
    /// <param name="typeCode">Код типу.</param>
    /// <param name="tableCode">Код таблиці.</param>
    public static string TableRegistryCode(string typeCode, string tableCode) => $"PRM_{typeCode}_{tableCode}";

    /// <summary>Код прихованого реєстру списку «лише для типу».</summary>
    /// <param name="typeCode">Код типу.</param>
    /// <param name="tableCode">Код таблиці.</param>
    /// <param name="columnCode">Код стовпця.</param>
    public static string ListRegistryCode(string typeCode, string tableCode, string columnCode)
        => $"PRM_{typeCode}_{tableCode}_{columnCode}";

    private static PermitTypeColumnDto Field(
        string code, string en, string ru, string dataType, bool required, bool key, int order, string? group = null)
        => new(
            code,
            new Dictionary<string, string> { ["en"] = en, ["ru"] = ru },
            dataType, null, required, key, group, null, null, null, null, null, null, order);
}
