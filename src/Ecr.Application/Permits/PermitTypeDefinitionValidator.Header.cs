using System.Globalization;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits;

/// <summary>
/// The header of a permit type (header editor): any fields, any codes. What a field means for the application is its role, so the
/// checks ask for roles and never for a code.
/// </summary>
public static partial class PermitTypeDefinitionValidator
{
    /// <summary>Data types of a header field: a permit has no list of its own in the header.</summary>
    private static readonly string[] HeaderDataTypes =
    [
        nameof(CellDataType.String), nameof(CellDataType.Int), nameof(CellDataType.Decimal), nameof(CellDataType.Bool), nameof(CellDataType.Date),
    ];

    /// <summary>Checks of a draft. <c>null</c> - the draft says nothing about the header.</summary>
    private static void ValidateHeader(IReadOnlyList<PermitTypeColumnDto>? fields, IReadOnlyList<PermitTypeColumnDto>? published)
    {
        if (fields is null)
        {
            return;
        }

        if (fields.Count > PermitTypeLimits.MaxColumnsPerTable)
        {
            throw Invalid(
                $"A header can have at most {PermitTypeLimits.MaxColumnsPerTable} fields.", "err.ECR-PRM-0422.headerTooManyFields",
                ("max", PermitTypeLimits.MaxColumnsPerTable.ToString(CultureInfo.InvariantCulture)));
        }

        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (!EcrCode.TryCreate(field.Code, out _))
            {
                throw Invalid($"Header field code {field.Code} is not allowed.", "err.ECR-PRM-0422.headerFieldCodeInvalid", ("item", field.Code ?? string.Empty));
            }

            if (!codes.Add(field.Code))
            {
                throw Invalid($"Header field {field.Code} is listed twice.", "err.ECR-PRM-0422.headerFieldDuplicate", ("item", field.Code));
            }

            if (!HasText(field.NameL10n))
            {
                throw Invalid($"Header field {field.Code} has no name.", "err.ECR-PRM-0422.nameRequired", ("item", field.Code));
            }

            RequireNameLength(field.NameL10n, field.Code);
            if (!HeaderDataTypes.Contains(field.DataType, StringComparer.Ordinal))
            {
                throw Invalid(
                    $"Header field {field.Code} can't have type {field.DataType}.", "err.ECR-PRM-0422.headerFieldType",
                    ("item", field.Code), ("dataType", field.DataType ?? string.Empty));
            }

            if (field.Group is not null && !EcrCode.TryCreate(field.Group, out _))
            {
                throw Invalid(
                    $"Group code {field.Group} of header field {field.Code} is not allowed.", "err.ECR-PRM-0422.groupCodeInvalid",
                    ("columnCode", field.Code), ("group", field.Group));
            }

            ValidateNumeric(field);
        }

        if (!fields.Any(f => f.Key))
        {
            throw Invalid("The header has no key field.", "err.ECR-PRM-0422.headerWithoutKey");
        }

        ValidateHeaderRoles(fields);
        if (published is not null)
        {
            ValidateHeaderAgainstPublished(fields, published);
        }
    }

    private static void ValidateHeaderRoles(IReadOnlyList<PermitTypeColumnDto> fields)
    {
        var types = PermitHeaderFields.Roles(published: null).ToDictionary(r => r.Code, r => r.DataType, StringComparer.Ordinal);

        // The header is a registry too: its field may have the role of a registry field (from an upgrade).
        CheckSystemRoles(
            "*", fields.Select(f => (f.Code, f.SystemRole)),
            types.Keys.Concat(Registries.RegistryFieldRoles.Allowed.Keys).ToHashSet(StringComparer.Ordinal));
        foreach (var field in fields)
        {
            if (field.SystemRole is { } role && types.TryGetValue(role, out var type) && !string.Equals(type, field.DataType, StringComparison.Ordinal))
            {
                throw Invalid(
                    $"Role {role} does not fit data type {field.DataType} of field {field.Code}.", "err.ECR-PRM-0422.roleType",
                    ("tableCode", "*"), ("item", field.Code), ("role", role), ("allowed", type));
            }
        }
    }

    /// <summary>A published field keeps the values of the permits: it stays, with its type; the key stays as it is.</summary>
    private static void ValidateHeaderAgainstPublished(IReadOnlyList<PermitTypeColumnDto> fields, IReadOnlyList<PermitTypeColumnDto> published)
    {
        var after = fields.ToDictionary(f => f.Code, StringComparer.OrdinalIgnoreCase);
        foreach (var before in published)
        {
            if (!after.TryGetValue(before.Code, out var next))
            {
                throw Invalid(
                    $"Header field {before.Code} is published and can't be removed.", "err.ECR-PRM-0422.headerFieldRemoved", ("item", before.Code));
            }

            if (!string.Equals(next.DataType, before.DataType, StringComparison.Ordinal))
            {
                throw Invalid(
                    $"The type of published header field {before.Code} can't be changed.", "err.ECR-PRM-0422.headerFieldRetyped",
                    ("item", before.Code), ("dataType", before.DataType));
            }
        }

        if (!published.Where(f => f.Key).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(fields.Where(f => f.Key).Select(f => f.Code)))
        {
            throw Invalid("The key of a published header can't be changed.", "err.ECR-PRM-0422.headerKeyChanged");
        }
    }

    /// <summary>What a draft may lack and a published version may not.</summary>
    private static void ValidateHeaderForPublish(IReadOnlyList<PermitTypeColumnDto>? fields)
    {
        if (fields is null)
        {
            return;
        }

        var roles = PermitHeaderFields.Roles(published: null);
        if (roles.FirstOrDefault(r => r.Required && !fields.Any(f => f.SystemRole == r.Code)) is { } missing)
        {
            throw Invalid($"No header field has role {missing.Code}.", "err.ECR-PRM-0422.headerRoleRequired", ("role", missing.Code));
        }

        // The form of a permit fills the fields with a role only. A required field it can't fill would stop every new permit.
        if (fields.FirstOrDefault(f => (f.Required || f.Key) && !roles.Any(r => r.Code == f.SystemRole)) is { } unfilled)
        {
            throw Invalid(
                $"Header field {unfilled.Code} is required but has no role.", "err.ECR-PRM-0422.headerRequiredWithoutRole", ("item", unfilled.Code));
        }
    }
}
