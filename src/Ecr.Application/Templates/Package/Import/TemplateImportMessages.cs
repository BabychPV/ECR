// src/Ecr.Application/Templates/Package/Import/TemplateImportMessages.cs
using System.Globalization;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// Ключі каталогу й параметри зауважень плану імпорту. Звіт несе ключ і ДАНІ (коди, лічильники), текст для людини складає
/// клієнт з каталогу (en/ru/kz); українське <c>detail</c>/<c>reason</c> лишається запасним текстом для журналів і API.
/// </summary>
public static class TemplateImportMessages
{
    /// <summary>Префікс ключів зауважень.</summary>
    public const string IssuePrefix = "templatePackage.msg.";

    /// <summary>Префікс ключів причин несумісності.</summary>
    public const string ReasonPrefix = "templatePackage.reasonMsg.";

    private const char Sep = '\u001F';

    /// <summary>Зауваження з ключем <c>templatePackage.msg.&lt;name&gt;</c> і параметрами.</summary>
    public static TemplateImportIssueDto Issue(
        string kind, string name, string location, string detail, params (string Key, string Value)[] values)
        => new(kind, location, detail) { MessageKey = IssuePrefix + name, Params = ToMap(values) };

    /// <summary>
    /// A finding with a text of its own for the reader (<see cref="MethodologyResultReads"/>) keeps it: the import says what saving says. Any other
    /// finding is the text of the parser inside the message <paramref name="name"/>.
    /// </summary>
    internal static TemplateImportIssueDto Finding(
        string kind, string name, string location, string detail, ExpressionDiagnostic finding, params (string Key, string Value)[] values)
        => finding.MessageKey is MethodologyResultReads.ColumnKey or MethodologyResultReads.RowKey or MethodologyResultReads.RelationKey
            ? new(kind, location, detail) { MessageKey = finding.MessageKey, Params = finding.MessageParams }
            : Issue(kind, name, location, detail, values);

    /// <summary>Параметр-перелік: коди через кому.</summary>
    public static string List(IEnumerable<string> items) => string.Join(", ", items);

    /// <summary>Число для параметра (інваріантно).</summary>
    public static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Причина несумісності у внутрішньому вигляді <c>код: текст␟ключ=значення…</c>: проходить крізь код плану як рядок і
    /// розбирається <see cref="Decode"/> у звіті.
    /// </summary>
    internal static string Reason(string code, string fallback, params (string Key, string Value)[] values)
        => $"{code}: {fallback}" + string.Concat(values.Select(v => $"{Sep}{v.Key}={v.Value}"));

    /// <summary>Причина без параметрів — запасний текст як був.</summary>
    internal static string Plain(string encoded) => encoded.Split(Sep)[0];

    /// <summary>Розбір внутрішнього вигляду причини.</summary>
    internal static TemplateImportReasonDto Decode(string encoded)
    {
        var parts = encoded.Split(Sep);
        var head = parts[0];
        var colon = head.IndexOf(':', StringComparison.Ordinal);
        var code = colon > 0 ? head[..colon].Trim() : head.Trim();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                map[part[..eq]] = part[(eq + 1)..];
            }
        }

        return new TemplateImportReasonDto(code, ReasonPrefix + code, map, head);
    }

    /// <summary>Усі коди причин, які може дати план (сторож: кожен має текст у сіді).</summary>
    public static readonly IReadOnlyList<string> ReasonCodes =
    [
        "registryHierarchyDiffers", "registryFieldTypeDiffers", "registryFieldRefDiffers", "registryEntriesUnavailable",
        "registryEntriesMissingInPackage", "registryRefersToPermitRegistry", "inactiveEntryRequired", "entryValueUnitUnsupported",
        "dependencyInaccessible", "permitRegistryExists", "permitDraftWithTables", "permitCategoryDiffers",
        "permitRegistryCodeMismatch", "permitListRegistryNotTable", "permitTypeDraftOpen", "permitTypeNotPublished",
        "permitGroupMemberUnknown", "permitGroupMemberNotPublished", "permitChoiceCodeNotReproducible", "permitChoiceMissingInBase",
        "permitRegistryMissing", "permitTypeRegistryMissing", "permitUnitMissing", "permitRuleKindUnsupported",
        "permitDefinitionInvalid", "registryFieldRefDiffersHidden", "permitRegistryCodeMismatchHidden",
    ];

    /// <summary>Усі імена зауважень (ключ <c>templatePackage.msg.&lt;name&gt;</c>), які може дати план чи обробник.</summary>
    public static readonly IReadOnlyList<string> IssueNames =
    [
        "versionRenamed", "missingUnit", "missingMethodology", "dependencyInaccessible", "incompatibleDependency",
        "expressionsNotChecked", "packageWarning", "publishWillFail", "registryRulesValidatedOnApply",
        "permitInactiveItemsSkipped", "inactiveEntriesSkipped", "entryOrderNotPreserved", "permitGroupMemberNotAccepted",
        "dependencyNotAccepted", "dependencyRequiredAdditions", "additionsSkipped", "existingDiffers", "expressionTooLong",
        "expressionInvalid", "structureInvalid", "publishCheck", "bindingsNotInPackage", "bindingDuplicate",
        "bindingColumnMissing", "bindingOnManualColumn", "bindingMatchInvalid", "bindingMatchKeyUnresolved",
        "bindingUnknownOutput", "formerReaderRules", "formerRolesUndecided",
    ];

    private static Dictionary<string, string> ToMap((string Key, string Value)[] values)
        => values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
}
