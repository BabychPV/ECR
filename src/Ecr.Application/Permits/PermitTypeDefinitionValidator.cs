// src/Ecr.Application/Permits/PermitTypeDefinitionValidator.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits;

/// <summary>
/// Перевірка визначення типу дозволу до збереження чернетки: усе, що можна сказати про склад типу, не торкаючись
/// реєстрів (Permits, PM-03). Відмова — <c>422 ECR-PRM-0422</c> з окремим <c>messageKey</c> на кожен випадок.
/// </summary>
/// <remarks>
/// ⚠ Перевірки, яким потрібна база (існування спільного довідника, одиниця виміру, дані в стовпці), тут не живуть:
/// їх робить публікація, коли реєстри змінюються. Правила виразів — рушій правил довідників при публікації.
/// ⛔ Ключ каталогу — повним літералом у кожній точці кидка.
/// </remarks>
public static class PermitTypeDefinitionValidator
{
    /// <summary>Типи стовпців, які дозволяє тип дозволу (підмножина типів реєстрів).</summary>
    private static readonly string[] DataTypes =
    [
        nameof(CellDataType.String), nameof(CellDataType.Int), nameof(CellDataType.Decimal),
        nameof(CellDataType.Bool), nameof(CellDataType.Date), nameof(CellDataType.Lookup),
    ];

    /// <summary>Назва й категорія; повертає розібрану категорію.</summary>
    /// <param name="name">Назва мовами каталогу.</param>
    /// <param name="category">Категорія рядком контракту.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRM-0422</c>.</exception>
    public static PermitCategory ValidateDetails(IReadOnlyDictionary<string, string>? name, string? category)
    {
        if (name is null || !name.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
        {
            throw Invalid("A permit type needs a name.", "err.ECR-PRM-0422.nameRequired", ("item", "type"));
        }

        RequireNameLength(name, "type");

        if (!PermitTypeCodec.TryCategory(category, out var parsed))
        {
            throw Invalid(
                $"Category \"{category}\" does not exist.", "err.ECR-PRM-0422.categoryUnknown", ("category", category ?? string.Empty));
        }

        return parsed;
    }

    /// <summary>Код реєстру шапки типу має вміщатися в код довідника.</summary>
    /// <param name="typeCode">Код типу.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRM-0422</c> <c>registryCodeInvalid</c>.</exception>
    public static void ValidateTypeCode(string typeCode)
    {
        var registryCode = PermitHeaderFields.HeaderRegistryCode(typeCode);
        if (!EcrCode.TryCreate(registryCode, out _))
        {
            throw Invalid(
                $"The header registry code \"{registryCode}\" is too long.", "err.ECR-PRM-0422.registryCodeInvalid",
                ("registryCode", registryCode));
        }
    }

    /// <summary>Перевіряє склад типу; <paramref name="published"/> — опублікований склад, який не можна зламати.</summary>
    /// <param name="typeCode">Код типу.</param>
    /// <param name="content">Склад чернетки.</param>
    /// <param name="published">Опублікований склад; <c>null</c> — тип ще не публікувався.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRM-0422</c>.</exception>
    public static void Validate(string typeCode, PermitTypeContent content, PermitTypeContent? published)
    {
        ArgumentNullException.ThrowIfNull(content);

        _ = ValidateDetails(content.NameL10n, content.Category);

        // ⛔ Межі розміру - ПЕРШИМИ, до будь-якого обходу складу: інакше циклам нижче (і рушієві правил) дістався б
        // склад на десятки тисяч стовпців (PA-A-06).
        ValidateSize(content);

        var tableCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in content.Tables)
        {
            if (!EcrCode.TryCreate(table.Code, out _))
            {
                throw Invalid($"The table code \"{table.Code}\" is not allowed.", "err.ECR-PRM-0422.tableCodeInvalid", ("tableCode", table.Code ?? string.Empty));
            }

            if (!tableCodes.Add(table.Code))
            {
                throw Invalid($"Table \"{table.Code}\" is repeated.", "err.ECR-PRM-0422.tableDuplicate", ("tableCode", table.Code));
            }

            var registryCode = PermitHeaderFields.TableRegistryCode(typeCode, table.Code);
            if (!EcrCode.TryCreate(registryCode, out _))
            {
                throw Invalid(
                    $"The table registry code \"{registryCode}\" is too long or not allowed.",
                    "err.ECR-PRM-0422.registryCodeInvalid",
                    ("registryCode", registryCode));
            }

            if (!HasText(table.NameL10n))
            {
                throw Invalid("A table needs a name.", "err.ECR-PRM-0422.nameRequired", ("item", table.Code));
            }

            RequireNameLength(table.NameL10n, table.Code);
        }

        foreach (var table in content.Tables)
        {
            ValidateColumns(typeCode, table, tableCodes);
            ValidateRules(table.Rules);
        }

        ValidateRules(content.Rules);
        ValidateSiblingCycles(content.Tables);

        if (published is not null)
        {
            ValidateAgainstPublished(content, published);
        }
    }

    /// <summary>Додаткові вимоги публікації: хоч одна таблиця.</summary>
    /// <param name="content">Склад чернетки.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRM-0422</c> <c>noTables</c>.</exception>
    public static void ValidateForPublish(PermitTypeContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.Tables.Count == 0)
        {
            throw Invalid("A type without any table cannot be published.", "err.ECR-PRM-0422.noTables");
        }
    }

    private static void ValidateColumns(string typeCode, PermitTypeTableDto table, HashSet<string> tableCodes)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var column in table.Columns)
        {
            if (!EcrCode.TryCreate(column.Code, out _))
            {
                throw Invalid(
                    $"The column code \"{column.Code}\" is not allowed.", "err.ECR-PRM-0422.columnCodeInvalid",
                    ("tableCode", table.Code), ("columnCode", column.Code ?? string.Empty));
            }

            if (string.Equals(column.Code, PermitHeaderFields.PermitFieldCode, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid(
                    $"The code \"{column.Code}\" is reserved for the permit reference.", "err.ECR-PRM-0422.columnCodeReserved",
                    ("tableCode", table.Code), ("columnCode", column.Code));
            }

            if (!codes.Add(column.Code))
            {
                throw Invalid(
                    $"Column \"{column.Code}\" is repeated.", "err.ECR-PRM-0422.columnDuplicate",
                    ("tableCode", table.Code), ("columnCode", column.Code));
            }

            if (!HasText(column.NameL10n))
            {
                throw Invalid("A column needs a caption.", "err.ECR-PRM-0422.nameRequired", ("item", column.Code));
            }

            RequireNameLength(column.NameL10n, column.Code);

            if (!DataTypes.Contains(column.DataType, StringComparer.Ordinal))
            {
                throw Invalid(
                    $"Column type \"{column.DataType}\" is not supported.", "err.ECR-PRM-0422.columnTypeUnknown",
                    ("columnCode", column.Code), ("dataType", column.DataType ?? string.Empty));
            }

            if (column.Group is not null && !EcrCode.TryCreate(column.Group, out _))
            {
                throw Invalid(
                    $"The group code \"{column.Group}\" of column \"{column.Code}\" is not allowed.", "err.ECR-PRM-0422.groupCodeInvalid",
                    ("columnCode", column.Code), ("group", column.Group));
            }

            ValidateNumeric(column);
            ValidateList(typeCode, table, column, tableCodes);
        }

        if (!table.Columns.Any(c => c.Key))
        {
            throw Invalid(
                $"Table \"{table.Code}\" has no key column: a row would have no address.",
                "err.ECR-PRM-0422.tableWithoutKey",
                ("tableCode", table.Code));
        }
    }

    private static void ValidateNumeric(PermitTypeColumnDto column)
    {
        if (column.Precision is null && column.Scale is null)
        {
            return;
        }

        var numeric = string.Equals(column.DataType, nameof(CellDataType.Decimal), StringComparison.Ordinal);
        if (!numeric
            || column.Precision is null
            || column.Precision is < 1 or > Ecr.Domain.Entities.Configuration.PermitFieldMeta.MaxPrecision
            || (column.Scale is { } scale && scale > column.Precision))
        {
            throw Invalid(
                $"Precision and scale of column \"{column.Code}\" are invalid: Decimal only, precision 1..38, scale not above precision.",
                "err.ECR-PRM-0422.numericFormat",
                ("columnCode", column.Code));
        }
    }

    private static void ValidateList(
        string typeCode, PermitTypeTableDto table, PermitTypeColumnDto column, HashSet<string> tableCodes)
    {
        var lookup = string.Equals(column.DataType, nameof(CellDataType.Lookup), StringComparison.Ordinal);
        var hasListData = column.ListScope is not null
                          || column.ListRegistryCode is not null
                          || column.SiblingTableCode is not null
                          || column.Choices is not null;

        if (!lookup)
        {
            if (hasListData)
            {
                throw Invalid(
                    $"Column \"{column.Code}\" is not a reference but has list settings.",
                    "err.ECR-PRM-0422.listForNonLookup",
                    ("columnCode", column.Code));
            }

            return;
        }

        if (column.ListScope is null || int.TryParse(column.ListScope, out _)
            || !Enum.TryParse<PermitListScope>(column.ListScope, ignoreCase: false, out var scope)
            || !Enum.IsDefined(scope))
        {
            throw Invalid(
                $"Column \"{column.Code}\" (Lookup) has no known list scope.",
                "err.ECR-PRM-0422.listInconsistent",
                ("columnCode", column.Code));
        }

        switch (scope)
        {
            case PermitListScope.SharedRegistry:
                if (string.IsNullOrWhiteSpace(column.ListRegistryCode) || column.SiblingTableCode is not null || column.Choices is not null)
                {
                    throw Invalid(
                        $"The shared list of column \"{column.Code}\" needs only the registry code.",
                        "err.ECR-PRM-0422.listInconsistent",
                        ("columnCode", column.Code));
                }

                break;

            case PermitListScope.TypeOnly:
                if (column.SiblingTableCode is not null)
                {
                    throw Invalid(
                        $"The \"for this type only\" list of column \"{column.Code}\" has no sibling table.",
                        "err.ECR-PRM-0422.listInconsistent",
                        ("columnCode", column.Code));
                }

                if (column.Choices is null || column.Choices.Count == 0)
                {
                    throw Invalid(
                        $"The \"for this type only\" list of column \"{column.Code}\" has no values.",
                        "err.ECR-PRM-0422.typeOnlyNoChoices",
                        ("columnCode", column.Code));
                }

                if (column.Choices.Any(string.IsNullOrWhiteSpace)
                    || column.Choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != column.Choices.Count)
                {
                    throw Invalid(
                        $"The list values of column \"{column.Code}\" are empty or repeated.",
                        "err.ECR-PRM-0422.choicesInvalid",
                        ("columnCode", column.Code));
                }

                var listCode = PermitHeaderFields.ListRegistryCode(typeCode, table.Code, column.Code);
                if (!EcrCode.TryCreate(listCode, out _))
                {
                    throw Invalid(
                        $"The list registry code \"{listCode}\" is too long.", "err.ECR-PRM-0422.registryCodeInvalid",
                        ("registryCode", listCode));
                }

                break;

            default:
                if (string.IsNullOrWhiteSpace(column.SiblingTableCode) || column.ListRegistryCode is not null || column.Choices is not null)
                {
                    throw Invalid(
                        $"The \"table of the same permit\" list of column \"{column.Code}\" needs only the table code.",
                        "err.ECR-PRM-0422.listInconsistent",
                        ("columnCode", column.Code));
                }

                if (string.Equals(column.SiblingTableCode, table.Code, StringComparison.OrdinalIgnoreCase)
                    || !tableCodes.Contains(column.SiblingTableCode))
                {
                    throw Invalid(
                        $"There is no sibling table \"{column.SiblingTableCode}\" for column \"{column.Code}\".",
                        "err.ECR-PRM-0422.siblingUnknown",
                        ("columnCode", column.Code), ("siblingTableCode", column.SiblingTableCode));
                }

                break;
        }
    }

    /// <summary>Таблиця, що посилається на сестринську, яка (через інші) посилається на неї, не публікується.</summary>
    private static void ValidateSiblingCycles(IReadOnlyList<PermitTypeTableDto> tables)
    {
        var edges = tables.ToDictionary(
            t => t.Code,
            t => t.Columns
                .Where(c => c.SiblingTableCode is not null)
                .Select(c => c.SiblingTableCode!)
                .ToList(),
            StringComparer.OrdinalIgnoreCase);

        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var path = new List<string>();

        foreach (var table in tables)
        {
            Visit(table.Code);
        }

        void Visit(string code)
        {
            if (state.TryGetValue(code, out var s))
            {
                if (s == 1)
                {
                    var chain = string.Join(" → ", path.SkipWhile(p => !string.Equals(p, code, StringComparison.OrdinalIgnoreCase)).Append(code));
                    throw Invalid($"References between tables form a cycle: {chain}.", "err.ECR-PRM-0422.siblingCycle", ("chain", chain));
                }

                return;
            }

            state[code] = 1;
            path.Add(code);
            foreach (var next in edges.GetValueOrDefault(code) ?? [])
            {
                Visit(next);
            }

            path.RemoveAt(path.Count - 1);
            state[code] = 2;
        }
    }

    private static void ValidateRules(IReadOnlyList<PermitTypeRuleDto> rules)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in rules)
        {
            if (!EcrCode.TryCreate(rule.Code, out _))
            {
                throw Invalid($"The check code \"{rule.Code}\" is not allowed.", "err.ECR-PRM-0422.ruleCodeInvalid", ("ruleCode", rule.Code ?? string.Empty));
            }

            if (!codes.Add(rule.Code))
            {
                throw Invalid($"Check \"{rule.Code}\" is repeated.", "err.ECR-PRM-0422.ruleDuplicate", ("ruleCode", rule.Code));
            }

            if (string.IsNullOrWhiteSpace(rule.Expression))
            {
                throw Invalid($"The expression of check \"{rule.Code}\" is empty.", "err.ECR-PRM-0422.ruleExpressionRequired", ("ruleCode", rule.Code));
            }

            if (rule.Severity is not ("Warn" or "Block"))
            {
                throw Invalid(
                    $"Severity \"{rule.Severity}\" of check \"{rule.Code}\" does not exist.", "err.ECR-PRM-0422.ruleSeverityUnknown",
                    ("ruleCode", rule.Code), ("severity", rule.Severity ?? string.Empty));
            }

            if (!HasText(rule.NameL10n))
            {
                throw Invalid("A check needs a name.", "err.ECR-PRM-0422.nameRequired", ("item", rule.Code));
            }

            RequireNameLength(rule.NameL10n, rule.Code);
        }
    }

    /// <summary>Кількість таблиць і стовпців у межах <see cref="PermitTypeLimits"/>.</summary>
    private static void ValidateSize(PermitTypeContent content)
    {
        if (content.Tables.Count > PermitTypeLimits.MaxTables)
        {
            throw Invalid(
                $"A type cannot have more than {PermitTypeLimits.MaxTables} tables.",
                "err.ECR-PRM-0422.tooManyTables",
                ("max", PermitTypeLimits.MaxTables.ToString(CultureInfo.InvariantCulture)));
        }

        var total = 0;
        foreach (var table in content.Tables)
        {
            if (table.Columns.Count > PermitTypeLimits.MaxColumnsPerTable)
            {
                throw Invalid(
                    $"Table \"{table.Code}\" cannot have more than {PermitTypeLimits.MaxColumnsPerTable} columns.",
                    "err.ECR-PRM-0422.tooManyColumns",
                    ("tableCode", table.Code ?? string.Empty),
                    ("max", PermitTypeLimits.MaxColumnsPerTable.ToString(CultureInfo.InvariantCulture)));
            }

            total += table.Columns.Count;
        }

        if (total > PermitTypeLimits.MaxColumnsTotal)
        {
            throw Invalid(
                $"A type cannot have more than {PermitTypeLimits.MaxColumnsTotal} columns in total.",
                "err.ECR-PRM-0422.tooManyColumnsTotal",
                ("max", PermitTypeLimits.MaxColumnsTotal.ToString(CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>Жодне значення назви не довше за <see cref="PermitTypeLimits.MaxNameLength"/>.</summary>
    /// <param name="text">Назва мовами каталогу.</param>
    /// <param name="item">Код того, чия це назва (<c>type</c> - сам тип).</param>
    private static void RequireNameLength(IReadOnlyDictionary<string, string>? text, string? item)
    {
        if (text is not null && text.Values.Any(v => v is not null && v.Length > PermitTypeLimits.MaxNameLength))
        {
            throw Invalid(
                $"The name \"{item}\" is longer than {PermitTypeLimits.MaxNameLength} characters.",
                "err.ECR-PRM-0422.textTooLong",
                ("item", item ?? string.Empty),
                ("max", PermitTypeLimits.MaxNameLength.ToString(CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>Опублікована таблиця не зникає, стовпець не видаляється й не міняє тип, ключ не змінюється.</summary>
    private static void ValidateAgainstPublished(PermitTypeContent content, PermitTypeContent published)
    {
        foreach (var before in published.Tables)
        {
            var after = content.Tables.FirstOrDefault(t => string.Equals(t.Code, before.Code, StringComparison.OrdinalIgnoreCase));
            if (after is null)
            {
                throw Invalid(
                    $"Table \"{before.Code}\" is published and cannot be removed.", "err.ECR-PRM-0422.tableRemoved",
                    ("tableCode", before.Code));
            }

            foreach (var column in before.Columns)
            {
                var next = after.Columns.FirstOrDefault(c => string.Equals(c.Code, column.Code, StringComparison.OrdinalIgnoreCase));
                if (next is null)
                {
                    throw Invalid(
                        $"Column \"{column.Code}\" is published and cannot be removed: rows refer to its values.",
                        "err.ECR-PRM-0422.columnRemoved",
                        ("tableCode", before.Code), ("columnCode", column.Code));
                }

                if (!string.Equals(next.DataType, column.DataType, StringComparison.Ordinal))
                {
                    throw Invalid(
                        $"The type of column \"{column.Code}\" is published and cannot change.", "err.ECR-PRM-0422.columnRetyped",
                        ("tableCode", before.Code), ("columnCode", column.Code));
                }
            }

            var keysBefore = before.Columns.Where(c => c.Key).Select(c => c.Code).Order(StringComparer.OrdinalIgnoreCase);
            var keysAfter = after.Columns.Where(c => c.Key).Select(c => c.Code).Order(StringComparer.OrdinalIgnoreCase);

            if (!keysBefore.SequenceEqual(keysAfter, StringComparer.OrdinalIgnoreCase))
            {
                throw Invalid(
                    $"The key of table \"{before.Code}\" is published and cannot change.", "err.ECR-PRM-0422.keyChanged",
                    ("tableCode", before.Code));
            }
        }
    }

    private static bool HasText(IReadOnlyDictionary<string, string>? text)
        => text is not null && text.Values.Any(v => !string.IsNullOrWhiteSpace(v));

    /// <remarks>
    /// ⚠ Ключ — повним літералом у точці кидка: сторож <c>ErrorTitleCatalogTests</c> звіряє з сідом саме літерали.
    /// </remarks>
    private static BusinessRuleException Invalid(string message, string messageKey, params (string Name, string Value)[] details)
    {
        var dictionary = new Dictionary<string, object?> { ["messageKey"] = messageKey };
        foreach (var (name, value) in details)
        {
            dictionary[name] = value;
        }

        return new BusinessRuleException(ErrorCodes.PermitTypeInvalid, message, dictionary);
    }

    /// <summary>Спільного довідника, на який посилається стовпець, немає (перевіряє той, хто має доступ до бази).</summary>
    /// <param name="columnCode">Стовпець.</param>
    /// <param name="registryCode">Код довідника.</param>
    public static BusinessRuleException SharedRegistryUnknown(string columnCode, string registryCode)
        => Invalid(
            $"The shared registry \"{registryCode}\" of column \"{columnCode}\" does not exist.",
            "err.ECR-PRM-0422.sharedRegistryUnknown",
            ("columnCode", columnCode), ("registryCode", registryCode));

    /// <summary>Мінімальна довжина причини публікації.</summary>
    public const int MinReasonLength = 10;

    /// <summary>Причина публікації не коротша за <see cref="MinReasonLength"/> (без пробілів по краях).</summary>
    /// <param name="reason">Причина.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRM-0422</c> <c>reasonTooShort</c>.</exception>
    public static void ValidateReason(string? reason)
    {
        if ((reason?.Trim().Length ?? 0) < MinReasonLength)
        {
            throw Invalid(
                $"The publication reason must have at least {MinReasonLength} characters.",
                "err.ECR-PRM-0422.reasonTooShort",
                ("min", MinReasonLength.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
