using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Templates;
using Ecr.Application.Tests.Calculations.Scripting;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;
using static Ecr.TestKit.InMemoryRegistryShapes;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// fx-registry-use-complete: cases where the resolver could be too narrow. The end-to-end cases (read by a calculation is recorded) are in
/// <c>MethodologyRegistryReadsTests</c>.
/// </summary>
[Trait("Requirement", "fx-registry-use-complete")]
public sealed class RegistryReadResolverTests
{
    /// <summary><c>FUEL.A → RA</c>, <c>FUEL.B → RB</c>; <c>RA.C → CA</c>, <c>RB.C → CB</c>; <c>FUEL.PARENT → UP.PARENT → TOP.C → CT</c>.</summary>
    private static InMemoryRegistryShapes Shapes() => new InMemoryRegistryShapes()
        .Add("FUEL", [Lookup("A", "RA"), Lookup("B", "RB"), Lookup("PARENT", "UP")])
        .Add("RA", [Lookup("C", "CA")])
        .Add("RB", [Lookup("C", "CB")])
        .Add("UP", [Lookup("PARENT", "TOP")])
        .Add("TOP", [Lookup("C", "CT")])
        .Add("CA", [Number]).Add("CB", [Number]).Add("CT", [Number])
        .Add("ALONE", [Number]);

    private static Ecr.Expressions.Binding.RegistryFieldShape Number => Field("D", CellDataType.Decimal);

    private static Ecr.Expressions.Binding.RegistryFieldShape Lookup(string code, string target) => Field(code, CellDataType.Lookup, lookup: target);

    /// <summary>One variable used twice: its registries count both times.</summary>
    [Fact]
    public void Second_use_of_a_variable_is_followed()
    {
        var (reads, unproven) = Resolve("""
            rows from T1;
            var k = key(row.FUEL);
            var x = 1 == 1 ? REGFIELD(k, "A") : REGFIELD(k, "B");
            output O : kg = REGFIELD(x, "C.D");
            """);

        Assert.False(unproven);
        Assert.Equal(["CA", "CB", "FUEL", "RA", "RB"], reads);
    }

    /// <summary>A parameter named as a variable, and a function applied to its own result: the names form a cycle.</summary>
    [Fact]
    public void Function_applied_to_its_own_result_is_followed()
    {
        var (reads, unproven) = Resolve("""
            rows from T1;
            function up(k) = REGFIELD(k, "PARENT");
            var k = key(row.FUEL);
            output O : kg = REGFIELD(up(up(k)), "C.D");
            """);

        Assert.False(unproven);
        Assert.Contains("TOP", reads);
        Assert.Contains("CT", reads);
    }

    /// <summary>
    /// The source of the entry is unknown: it can belong to any registry the run loads - named in the text (before or after the read), or
    /// reached from a lookup column.
    /// </summary>
    [Theory]
    [InlineData("output N : kg = REGCOUNT(\"RB\", true); output O : kg = REGFIELD(key(row.OTHER), \"C.D\");", "CB")]
    [InlineData("output O : kg = REGFIELD(key(row.OTHER), \"C.D\"); output N : kg = REGCOUNT(\"RB\", true);", "CB")]
    [InlineData("output O : kg = REGFIELD(key(row.OTHER), \"C.D\");", "RA,CA,RB,CB,TOP,CT")]
    public void Unproven_entry_can_come_from_every_loaded_registry(string outputs, string expected)
    {
        var (reads, unproven) = Resolve("rows from T1; " + outputs);

        Assert.True(unproven);
        Assert.All(expected.Split(','), r => Assert.Contains(r, reads));
        Assert.DoesNotContain("ALONE", reads);
    }

    /// <summary>A registry that is only possible is not reported as a certain read through another registry.</summary>
    [Fact]
    public void Unproven_path_claims_no_more_than_possible()
    {
        var script = Compile("rows from T1; output O : kg = REGFIELD(key(row.OTHER), \"A.C.D\");", false);

        var (reads, _) = RegistryReadResolver.Resolve(RegistryReadScopeBuilder.Of(script), Columns, Shapes());

        Assert.Contains("CA", reads.Select(r => r.RegistryCode));
        Assert.All(reads, r => Assert.Equal(RegistryReadReasons.PossibleLookupColumn, r.Reason));
    }

    /// <summary>A library calls its own function with a known entry; importers can still call it with theirs.</summary>
    [Theory]
    [InlineData("function f(k) = REGFIELD(k, \"D\"); function g(a) = f(REGFIND(\"ALONE\", a));")]
    [InlineData("function f(k) = REGFIELD(k, \"D\");")]
    public void Library_parameter_is_unproven_although_the_library_calls_the_function(string text)
    {
        var library = Compile(text, isLibrary: true);

        var (_, unproven) = RegistryReadResolver.Resolve(RegistryReadScopeBuilder.Of(library), [], Shapes(), calledFromOutside: true);

        Assert.True(unproven);
    }

    /// <summary>A library that reads only what it names needs nothing from its importers.</summary>
    [Fact]
    public void Library_with_its_own_entries_is_proven()
    {
        var library = Compile("function g(a) = REGFIELD(REGFIND(\"ALONE\", a), \"D\");", isLibrary: true);

        var (_, unproven) = RegistryReadResolver.Resolve(RegistryReadScopeBuilder.Of(library), [], Shapes(), calledFromOutside: true);

        Assert.False(unproven);
    }

    /// <summary>
    /// F158: <c>REGFIND</c> compares the fields of the key, so a changed value of one of them is read too: the formula finds nothing or another
    /// record. Without a key it compares the code of the record, and that never changes.
    /// </summary>
    [Fact]
    [Trait("Requirement", "changed-value-readers")]
    public void A_record_found_by_its_key_reads_the_fields_of_the_key()
    {
        var shapes = Shapes().Add(
            "KEYED", [Field("PART", CellDataType.String), Field("OTHER", CellDataType.String), Number], [new("PK", IsPrimary: true, ["PART", "OTHER"])]);
        var script = Compile("rows from T1; output O : kg = REGFIELD(REGFIND(\"KEYED\", \"a\", \"b\"), \"D\");", false);

        var reads = RegistryReadResolver.FieldReads(RegistryReadScopeBuilder.Of(script), Columns, shapes);

        Assert.Equal(["KEYED.D", "KEYED.OTHER", "KEYED.PART"], reads
            .Select(r => r.RegistryCode + "." + string.Join('.', r.Path ?? [])).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>An entry out of the header of the document is proven by the field of the header, not by a column of the same name.</summary>
    [Theory]
    [Trait("Requirement", "F400-7")]
    [InlineData("header.FUEL", false)]
    [InlineData("header.Fuel", false)]
    [InlineData("header.OTHER", true)]
    [InlineData("key(row.FUEL)", true)]
    public void An_entry_of_the_header_belongs_to_the_registry_of_the_field(string source, bool unproven)
    {
        var script = Compile($"rows from T1; output O : kg = REGFIELD({source}, \"A.C\");", false);

        var (reads, unknown) = RegistryReadResolver.Resolve(
            RegistryReadScopeBuilder.Of(script), [new(TemplateRegistryUses.HeaderColumnCode("FUEL"), "FUEL", 1, HasDefault: false)], Shapes());

        Assert.Equal(unproven, unknown);
        if (!unproven)
        {
            Assert.Equal(["FUEL", "RA"], reads.Select(r => r.RegistryCode));
        }
    }

    private static readonly LookupColumn[] Columns = [new("FUEL", "FUEL", 1, HasDefault: false)];

    private static (List<string> Reads, bool Unproven) Resolve(string text)
    {
        var (reads, unproven) = RegistryReadResolver.Resolve(RegistryReadScopeBuilder.Of(Compile(text, false)), Columns, Shapes());
        return ([.. reads.Select(r => r.RegistryCode)], unproven);
    }

    private static Ecr.Scripting.CompiledScript Compile(string text, bool isLibrary)
    {
        var compiled = ScriptTestKit.Compile(text, isLibrary);
        Assert.Empty(compiled.Diagnostics);
        return compiled.Script!;
    }
}
