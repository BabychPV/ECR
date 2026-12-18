using Ecr.Application.Calculations.Scripting.Migration;
using Ecr.MethodologyScriptMigration.Conversion;
using Ecr.Scripting;
using Xunit;

namespace Ecr.MethodologyScriptMigration.Tests;

/// <summary>
/// ✎ integ-ms-script-rules (паритет, AC-U): для КОЖНОЇ версії, переведеної з формул у скрипт, правила, виведені з умов
/// <c>where</c> скрипта (<see cref="MatchRules"/>), — рівно правила формульного джерела для кожної таблиці речення: той самий
/// набір рівностей (диз'юнктів), а «правило без умови» — «усі рядки». Виведення — точне, тож підказки, коди правил і
/// застосовність обов'язкових входів скрипта такі самі, як були у формульної версії.
/// </summary>
public sealed class DerivedRulesParityTests
{
    public static TheoryData<string> CorpusCodes()
    {
        var data = new TheoryData<string>();
        foreach (var source in PackageCorpus.Load().Where(s => !s.IsLibrary && s.RowsClauses.Count > 0))
        {
            data.Add(source.MethodologyCode);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CorpusCodes))]
    public void Корпус_виведені_правила_дорівнюють_формульним(string methodologyCode)
    {
        var sources = PackageCorpus.Load();
        var common = Compile(sources.Single(s => s.IsLibrary), null);
        var source = sources.Single(s => s.MethodologyCode == methodologyCode);
        AssertParity(source, Compile(source, common));
    }

    public static TheoryData<string> Synthetic() => new()
    {
        "one-pair", "two-pairs", "or-of-rules", "product", "entry", "whole-table", "two-tables",
    };

    [Theory]
    [MemberData(nameof(Synthetic))]
    public void Синтетичні_набори_правил_виводяться_назад_без_втрат(string name)
    {
        static SourceRule R(params (string C, string V)[] pairs)
            => new([.. pairs.Select(p => new SourceMatchPair(p.C, p.V.StartsWith('@')
                ? SourceMatchValue.OfEntry("REG", p.V[1..])
                : SourceMatchValue.OfText(p.V)))]);

        SourceRowsClause[] clauses = name switch
        {
            "one-pair" => [new(["T1"], [R(("KIND", "Gas"))], [])],
            "two-pairs" => [new(["T1"], [R(("KIND", "Gas"), ("FUEL", "Diesel"))], [])],
            "or-of-rules" => [new(["T1"], [R(("KIND", "Gas")), R(("KIND", "Oil")), R(("FUEL", "Coal"))], [])],
            "product" => [new(["T1"], [R(("A", "1"), ("B", "x")), R(("A", "1"), ("B", "y")), R(("A", "2"), ("B", "x")), R(("A", "2"), ("B", "y"))], [])],
            "entry" => [new(["T1"], [R(("FUEL", "@Gasoline")), R(("FUEL", "@Diesel"))], [])],
            "whole-table" => [new(["T1"], [R(("KIND", "Gas")), R()], [])],
            "two-tables" => [new(["T1"], [R(("KIND", "Gas"))], []), new(["T2"], [R(("K2", "x")), R(("K2", "y"))], [])],
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        var text = string.Concat(clauses.Select(RowsClauseWriter.Write)) + "output O : t = 1;\n";
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(Ecr.Domain.Enums.NumericMode.Legacy, false));
        Assert.True(compiled.Diagnostics.Count == 0, string.Join("; ", compiled.Diagnostics.Select(d => d.Code)) + "\n" + text);
        AssertParity(new VersionSource { MethodologyCode = name, RowsClauses = clauses }, compiled.Script!);
    }

    private static CompiledScript Compile(VersionSource source, CompiledScript? common)
    {
        var converted = ScriptConverter.Convert(source);
        Assert.NotNull(converted.Text);
        var compiled = ScriptCompiler.Compile(
            converted.Text!,
            new ScriptCompileOptions(source.NumericMode, source.IsLibrary, code => code == PackageCorpus.LibraryCode ? common : null));
        Assert.True(compiled.Diagnostics.Count == 0, string.Join("; ", compiled.Diagnostics.Select(d => d.Code + " " + d.Message)));
        return compiled.Script!;
    }

    private static void AssertParity(VersionSource source, CompiledScript script)
    {
        var checkedTables = 0;
        foreach (var expected in source.RowsClauses)
        {
            foreach (var table in expected.TableCodes)
            {
                var clause = Assert.Single(script.Rows, c => c.Tables.Any(t => string.Equals(t.ToString(), table, StringComparison.OrdinalIgnoreCase)));
                var derived = MatchRules.Derive(clause.Where);
                Assert.True(derived.Recognized, $"{source.MethodologyCode}/{table}: умову не розпізнано — {derived.Text}");

                var want = expected.Rules.Any(r => r.Pairs.Count == 0)
                    ? new HashSet<string>(StringComparer.Ordinal) { string.Empty }
                    : expected.Rules.Select(Key).ToHashSet(StringComparer.Ordinal);
                var got = derived.Terms.Select(MatchRules.Key).ToHashSet(StringComparer.Ordinal);
                Assert.True(
                    want.SetEquals(got),
                    $"{source.MethodologyCode}/{table}: формульні [{string.Join(" | ", want.Order())}] ≠ виведені [{string.Join(" | ", got.Order())}]");
                checkedTables++;
            }
        }

        Assert.True(checkedTables > 0, $"{source.MethodologyCode}: жодної таблиці не перевірено");
    }

    private static string Key(SourceRule rule)
        => MatchRules.Key(new MatchRuleTerm([.. rule.Pairs.Select(p => new MatchRuleAtom(
            p.ColumnCode,
            p.Value.IsEntry ? new MatchValue.Entry(p.Value.RegistryCode!, p.Value.EntryCode!) : new MatchValue.Text(p.Value.Text!)))]));
}
