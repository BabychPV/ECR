using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Every refusal of the product with the KIND of each parameter it really has. The sentence is made of texts, numbers and names; a list
/// is not put into it, and nobody says so: the person sees <c>{periodKeys}</c>, or a sentence that keeps silent about the list.
/// </summary>
/// <remarks>
/// <para>
/// The other guards of placeholders (<see cref="MessageKeyRatchetTests"/> and its neighbours) compare names, so a list with the right
/// name passes them. Here the kinds are read from the compiled code: the initializer of the details that holds <c>messageKey</c>.
/// </para>
/// <para>
/// Not seen here: a refusal whose key comes from a variable or a factory, a parameter added after the initializer, and a value that is
/// absent only sometimes. A placeholder without any parameter is the matter of the guards of names.
/// </para>
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Architecture)]
public sealed partial class RefusalParameterKindsTests
{
    private const string DetailsType = "System.Collections.Generic.Dictionary`2<System.String,System.Object>";

    private const string TextKind = "System.String";

    /// <summary>The codes of the reasons: they choose the sentence, and the sentence says the reason.</summary>
    private const string ReasonCodes = "refusals";

    /// <summary>
    /// Lists the sentence does not have to mention, with the reason. Key: the message without <c>err.ECR-</c>, then the parameter.
    /// </summary>
    private static readonly Dictionary<string, string> Answered = new(StringComparer.Ordinal)
    {
        ["CALC-0422.scriptResultCycle:methodologyVersionIds"] = "The sheets of the cycle are in the sentence ({sheets}).",
        ["CALC-0422.scriptResultCycle:tableInstanceIds"] = "The sheets of the cycle are in the sentence ({sheets}).",
        ["CALC-0422.scriptResultCycle:tables"] = "The sheets of the cycle are in the sentence ({sheets}).",
        ["CELL-0409.concurrentChange:conflicts"] = "The grid opens the list (ConflictPanel).",
        ["CELL-4223.permitNotCoveringMonths:cells"] = "The sentence names the permit and the months; the grid marks the cells (saveErrors.ts).",
        ["CELL-4225.splitRequired:cells"] = "The sentence names the row, the month and the permits; the grid marks the cells (saveErrors.ts).",
        ["DOC-0422.sheetGroupRules:violations"] = "The window of a new document lists the broken rules (groupRuleViolations.ts).",
        ["DOC-4092.documentLimitReached:existingDocumentIds"] = "The window of a new document offers to open them.",
        ["HDR-0422.requiredAtSubmit:fields"] = "The fields are in the sentence ({headerFieldCodes}).",
        ["INT-0404.sourcePathNotFound:suggestions"] = "The check of a path shows them (piafProbeApi.ts).",
        ["PRD-0409.openDocumentReopens:periodKeys"] = "The months are in the sentence ({periods}).",
        ["PRD-0409.templateWindowWider:widerTemplates"] = "The templates are in the sentence ({templates}).",
        ["PRJ-0422.yearArchived:periodKeys"] = "All months of the year the sentence is about.",
        ["RDS-0422.invalid:diagnostics"] = "The window of the publication lists them (PublishDatasetDialog).",
        ["REG-4221.ruleViolated:violations"] = "The sentence has the first of them ({rule}, {message}).",
        ["ROW-0409.fixedRowMode:rowKeys"] = "The refusal is about the table: it takes no row key at all.",
        ["ROW-0409.rowKeyExists:rowKeys"] = "The only key is in the sentence ({rowKey}).",
        ["SEC-0409.dangerousRoleNeedsConfirmation:dangerousPermissions"] = "The permissions are in the sentence ({permissions}).",
        ["SUB-4221.hiddenIssues:messages"] = "On purpose: the issues are outside what the person may see.",
        ["SUB-4221.hiddenIssuesApprove:messages"] = "On purpose: the issues are outside what the person may see.",
        ["TMPL-0409.documentLimitBelowExistingHidden:documentIds"] = "On purpose: some of the documents are outside what the person may see.",
    };

    private static readonly Lazy<IReadOnlyList<Refusal>> Product = new(ReadProduct);

    /// <summary>Red before the fix: <c>archivePeriodsChanged</c> has its months as a list, in all three languages.</summary>
    [Fact]
    public async Task No_placeholder_of_a_refusal_stays_in_the_sentence_a_person_reads()
    {
        var violations = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var refusal in Product.Value)
        {
            foreach (var key in refusal.Keys)
            {
                foreach (var language in RefusalSentences.Languages)
                {
                    if (await ViolationAsync(refusal, key, language) is { } violation)
                    {
                        violations.Add(violation);
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "The person reads a name in braces instead of the value: the parameter is a list, and only texts, numbers and names are put "
            + "into a sentence. Give a ready text beside the list:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    /// <summary>Red before the fix: e.g. <c>openPeriods</c> refuses because of open months and does not say which or how many.</summary>
    [Fact]
    public void No_refusal_leaves_out_its_list_without_a_word()
    {
        var violations = Silent(Product.Value).Where(s => !Answered.ContainsKey(s.Key)).Select(s => $"  {s.Key} ({s.Where})").ToList();

        Assert.True(
            violations.Count == 0,
            "The refusal has a list, but the sentence has neither the list nor its length, and no screen shows it. Put it into the "
            + "sentence, or name the place that shows it in Answered:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    /// <summary>Red before the fix: two refusals of the move to another version send the person to <c>mappingColumns</c>, which no screen shows.</summary>
    [Fact]
    public void No_refusal_sends_the_person_to_a_list_by_its_technical_name()
    {
        var violations = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var refusal in Product.Value)
        {
            foreach (var key in refusal.Keys)
            {
                foreach (var language in RefusalSentences.Languages)
                {
                    var words = Placeholder().Replace(RefusalSentences.Catalog(language).Strings[key], string.Empty);
                    foreach (var list in refusal.Lists.Where(l => l.Any(char.IsUpper) && Regex.IsMatch(words, $@"\b{l}\b")))
                    {
                        violations.Add($"  {key} ({language}): \"{list}\"");
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "The sentence points at a list of the answer by the name it has in the program; the person does not see that list:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    /// <summary>An exception without its refusal hides the next one with the same name.</summary>
    [Fact]
    public void Every_exception_still_has_its_refusal()
    {
        var silent = Silent(Product.Value).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);

        var stale = Answered.Keys.Where(k => !silent.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "Remove from Answered: " + string.Join(", ", stale));
    }

    /// <summary>A broken search would make every test here green.</summary>
    [Fact]
    public void The_search_sees_the_refusals_of_the_product_and_the_kinds_of_their_parameters()
    {
        Assert.True(Product.Value.Sum(r => r.Keys.Count) > 1_000, $"Refusals found: {Product.Value.Count}.");
        Assert.True(Product.Value.Count(r => r.Lists.Any()) > 40, "Refusals with a list are not seen.");

        var open = Assert.Single(Product.Value, r => r.Keys.Contains("err.ECR-PRD-0409.openPeriods"));
        Assert.Contains("projectId", open.Kinds.Keys);
        Assert.Equal(TextKind, Assert.Single(open.Kinds["projectId"]));
    }

    /// <summary>Control, green today: a list in a placeholder is found, and the same list given as a text, a number or a name is not.</summary>
    [Fact]
    public async Task The_rule_is_red_for_a_list_and_green_for_a_ready_text()
    {
        using var module = ModuleDefinition.ReadModule(typeof(RefusalSamples).Assembly.Location);
        var samples = module.GetTypes()
            .Single(t => t.Name == nameof(RefusalSamples)).Methods
            .SelectMany(RefusalsOf)
            .ToDictionary(r => r.Where.Split("::")[1], StringComparer.Ordinal);

        var list = samples[nameof(RefusalSamples.List)];
        var text = samples[nameof(RefusalSamples.Text)];
        foreach (var language in RefusalSentences.Languages)
        {
            var violation = await ViolationAsync(list, RefusalSamples.Key, language);
            Assert.Contains("{periods}", violation, StringComparison.Ordinal);
            Assert.Null(await ViolationAsync(text, RefusalSamples.Key, language));
        }

        Assert.Equal(["periods"], list.Lists);
        Assert.Empty(text.Lists);
        Assert.Equal(["maybe"], samples[nameof(RefusalSamples.MaybeList)].Lists);
    }

    /// <summary>What is wrong with the sentence in this language; <c>null</c> - nothing.</summary>
    private static async Task<string?> ViolationAsync(Refusal refusal, string key, string language)
    {
        var details = new Dictionary<string, object?>(StringComparer.Ordinal) { [UiStringResolver.MessageKeyDetail] = key };
        foreach (var (name, kinds) in refusal.Kinds)
        {
            details[name] = Sample(kinds);
        }

        var sentence = await RefusalSentences.OfAsync(new BusinessRuleException("ECR-TEST-0422", RefusalSentences.Raw, details), language);
        if (sentence == RefusalSentences.Raw)
        {
            return $"  {key} ({language}, {refusal.Where}): no sentence at all";
        }

        // A parameter that was only seen as absent has no kind, so nothing is known about its sentence.
        var left = Placeholder().Matches(sentence)
            .Where(m => refusal.Kinds.TryGetValue(m.Groups[1].Value, out var kinds) && kinds.Count > 0)
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return left.Count == 0
            ? null
            : $"  {key} ({language}, {refusal.Where}): {string.Join(", ", left)} in \"{sentence}\"";
    }

    /// <summary>A value of the kind the refusal really has.</summary>
    private static object? Sample(IReadOnlyList<string> kinds) => kinds switch
    {
        [] => null,
        _ when kinds.Any(IsList) => new List<int> { 202601, 202602 },
        _ when kinds.Any(k => k.EndsWith(".LocalizedText", StringComparison.Ordinal)) => new LocalizedText(
            RefusalSentences.Languages.ToDictionary(language => language, _ => "Sample")),
        _ when kinds.Any(k => k is "System.Int32" or "System.Int64" or "System.Decimal") => 7,
        _ when kinds.Contains("System.DateTime") => new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        _ => "Sample",
    };

    /// <summary>Lists that neither the sentence nor its number of items mentions.</summary>
    private static IEnumerable<(string Key, string Where)> Silent(IEnumerable<Refusal> refusals)
    {
        foreach (var refusal in refusals)
        {
            var lists = refusal.Lists.Where(l => l != ReasonCodes).ToList();

            // Many sentences share one set of details with several lists: which list belongs to which sentence is not seen here.
            if (refusal.Keys.Count > 1 && lists.Count > 1)
            {
                continue;
            }

            foreach (var key in refusal.Keys)
            {
                var said = Placeholder().Matches(RefusalSentences.Catalog("en").Strings[key]).Select(m => m.Groups[1].Value).ToList();
                foreach (var list in lists.Where(l => !said.Contains(l) && !said.Any(p => NumberOfItems().IsMatch(p))))
                {
                    yield return ($"{key["err.ECR-".Length..]}:{list}", refusal.Where);
                }
            }
        }
    }

    private static List<Refusal> ReadProduct()
    {
        var found = new List<Refusal>();
        foreach (var path in Directory.GetFiles(AppContext.BaseDirectory, "Ecr.*.dll").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Contains("Test", StringComparison.Ordinal))
            {
                continue;
            }

            using var module = ModuleDefinition.ReadModule(path);
            found.AddRange(module.GetTypes().SelectMany(t => t.Methods).SelectMany(RefusalsOf));
        }

        // A key without a text is the matter of the guard of the keys.
        var texts = RefusalSentences.Catalog("en").Strings;
        return [.. found
            .Select(r => r with { Keys = [.. r.Keys.Where(k => k.StartsWith("err.ECR-", StringComparison.Ordinal) && texts.ContainsKey(k))] })
            .Where(r => r.Keys.Count > 0)];
    }

    /// <summary>The details built in the method: <c>new Dictionary&lt;string, object?&gt; { ["messageKey"] = …, [name] = value }</c>.</summary>
    private static List<Refusal> RefusalsOf(MethodDefinition method)
    {
        var found = new List<Refusal>();
        if (!method.HasBody)
        {
            return found;
        }

        var code = method.Body.Instructions.Where(i => i.OpCode.Code != Code.Nop).ToList();
        List<string> keys = [];
        Dictionary<string, IReadOnlyList<string>>? kinds = null;
        string? name = null;
        var from = 0;
        for (var i = 0; i < code.Count; i++) // from the first one: a method may begin with the details
        {
            if (IsDetails(code[i], ".ctor"))
            {
                keys = [];
                kinds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                found.Add(new Refusal(Where(method), keys, kinds));
                name = null;
            }
            else if (kinds is not null && i > 1 && code[i].OpCode.Code == Code.Ldstr && code[i - 1].OpCode.Code == Code.Dup
                     && (IsDetails(code[i - 2], ".ctor") || IsDetails(code[i - 2], "set_Item")))
            {
                name = (string)code[i].Operand;
                from = i + 1;
            }
            else if (kinds is not null && name is not null && IsDetails(code[i], "set_Item"))
            {
                if (name == UiStringResolver.MessageKeyDetail)
                {
                    keys.AddRange(code.GetRange(from, i - from).Where(x => x.OpCode.Code == Code.Ldstr).Select(x => (string)x.Operand).Distinct());
                }
                else
                {
                    kinds[name] = KindsOf(method, code, from, i);
                }

                name = null;
            }
        }

        return found;
    }

    /// <summary>Kinds of the value put by the instruction <paramref name="end"/>: one, or one per branch of a condition; without <c>null</c>.</summary>
    private static List<string> KindsOf(MethodDefinition method, List<Instruction> code, int from, int end)
    {
        var values = new List<Instruction> { code[end - 1] };
        for (var i = from + 1; i < end; i++)
        {
            if (code[i].OpCode.Code is Code.Br or Code.Br_S && Target(code[i]) == code[end])
            {
                values.Add(code[i - 1]);
            }
        }

        return [.. values.Where(v => v.OpCode.Code != Code.Ldnull).Select(v => KindOf(method, v)).Distinct(StringComparer.Ordinal)];
    }

    private static Instruction Target(Instruction branch)
    {
        var target = (Instruction)branch.Operand;
        while (target.OpCode.Code == Code.Nop && target.Next is { } next)
        {
            target = next;
        }

        return target;
    }

    /// <summary>The type the instruction leaves; what is not recognized counts as a text, so it is never blamed.</summary>
    private static string KindOf(MethodDefinition method, Instruction value)
    {
        var type = value.Operand switch
        {
            TypeReference array when value.OpCode.Code == Code.Newarr => new ArrayType(array),
            TypeReference boxed => boxed,
            FieldReference field => field.FieldType,
            MethodReference made when value.OpCode.Code == Code.Newobj => made.DeclaringType,
            MethodReference called => Returned(called),
            VariableDefinition variable => variable.VariableType,
            ParameterDefinition parameter => parameter.ParameterType,
            _ => Short(method, value.OpCode.Code),
        };
        return type?.FullName ?? TextKind;
    }

    /// <summary>The short forms carry the number of the variable or of the parameter in the code itself.</summary>
    private static TypeReference? Short(MethodDefinition method, Code code)
    {
        if (code is >= Code.Ldloc_0 and <= Code.Ldloc_3)
        {
            return method.Body.Variables[code - Code.Ldloc_0].VariableType;
        }

        if (code is >= Code.Ldarg_0 and <= Code.Ldarg_3)
        {
            var index = code - Code.Ldarg_0 - (method.HasThis ? 1 : 0);
            return index < 0 ? method.DeclaringType : method.Parameters[index].ParameterType;
        }

        return null;
    }

    /// <summary>The type a call returns, with the type parameter of the call replaced by its argument.</summary>
    private static TypeReference Returned(MethodReference called) => called.ReturnType switch
    {
        GenericParameter { Type: GenericParameterType.Method } own when called is GenericInstanceMethod of => of.GenericArguments[own.Position],
        GenericParameter { Type: GenericParameterType.Type } own when called.DeclaringType is GenericInstanceType of => of.GenericArguments[own.Position],
        var type => type,
    };

    private static bool IsDetails(Instruction instruction, string member)
        => instruction.Operand is MethodReference called && called.Name == member && called.DeclaringType.FullName == DetailsType;

    private static bool IsList(string kind)
        => kind.StartsWith("System.Collections.", StringComparison.Ordinal) || kind.StartsWith("System.Linq.", StringComparison.Ordinal)
           || kind.EndsWith("[]", StringComparison.Ordinal);

    private static string Where(MethodDefinition method)
        => string.Create(CultureInfo.InvariantCulture, $"{method.DeclaringType.FullName}::{method.Name}");

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex Placeholder();

    /// <summary>A placeholder that says how many.</summary>
    [GeneratedRegex("(?:Count|Edits|Length)$|^(?:count|total|groups|entries)$")]
    private static partial Regex NumberOfItems();

    /// <summary>One set of details of a refusal.</summary>
    /// <param name="Where">Type and method.</param>
    /// <param name="Keys">Messages it may have.</param>
    /// <param name="Kinds">Types of each parameter; empty - only ever absent.</param>
    private sealed record Refusal(string Where, IReadOnlyList<string> Keys, IReadOnlyDictionary<string, IReadOnlyList<string>> Kinds)
    {
        public IEnumerable<string> Lists => Kinds.Where(k => k.Value.Any(IsList)).Select(k => k.Key);
    }
}

/// <summary>Refusals the rule is proven on: read from the compiled code like those of the product.</summary>
internal static class RefusalSamples
{
    /// <summary>A message of the product with <c>{projectCode}</c> and <c>{periods}</c>.</summary>
    public const string Key = "err.ECR-PRD-0409.archivePeriodsChanged";

    public static Dictionary<string, object?> List(IReadOnlyList<int> months) => new()
    {
        ["messageKey"] = Key,
        ["projectId"] = "10",
        ["periods"] = months,
    };

    public static Dictionary<string, object?> Text(IReadOnlyList<int> months) => new()
    {
        ["messageKey"] = Key,
        ["projectId"] = "10",
        ["periods"] = string.Join(", ", months),
    };

    public static Dictionary<string, object?> MaybeList(IReadOnlyList<int> months) => new()
    {
        ["messageKey"] = Key,
        ["maybe"] = months.Count > 0 ? months.ToList() : null,
        ["number"] = months.Count,
    };
}
