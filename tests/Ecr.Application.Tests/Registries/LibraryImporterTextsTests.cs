using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Scripting;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>What the publication of a library says about its importers: the first ones by name, the rest as a number.</summary>
[Trait("Requirement", "F95b")]
public sealed class LibraryImporterTextsTests
{
    private static readonly ScriptDiagnostic Fault = new(
        "unknownImportMember", 1, 1, 1, "Library L has no member f.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["library"] = "L", ["member"] = "f" });

    [Fact]
    public void Ten_importers_are_named_and_the_rest_is_a_number()
    {
        var texts = LibraryImporterCheck.Texts(strings: null, "L", Stopped(12), mayOpen: true);

        Assert.Equal(11, texts.Count);
        Assert.StartsWith("M1 1.0 cannot be calculated with this version of L: Library L has no member f. Its months", texts[0], StringComparison.Ordinal);
        Assert.Contains(" 2 more remarks", texts[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Ten_importers_need_no_number()
        => Assert.All(
            LibraryImporterCheck.Texts(strings: null, "L", Stopped(10), mayOpen: true),
            text => Assert.Contains("cannot be calculated", text, StringComparison.Ordinal));

    [Fact]
    public void Who_may_not_open_methodologies_gets_only_the_number()
    {
        var text = Assert.Single(LibraryImporterCheck.Texts(strings: null, "L", Stopped(3), mayOpen: false));

        Assert.Contains(" 3 more remarks", text, StringComparison.Ordinal);
        Assert.DoesNotContain("M1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_reason_is_in_the_language_of_the_person()
    {
        var strings = new UiStringCatalog("ru", 1, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LibraryImporterCheck.StoppedKey] = "[{reader}|{library}|{reason}]",
            ["script.unknownImportMember"] = "({library}.{member}).",
        });

        Assert.Equal("[M1 1.0|L|(L.f)]", Assert.Single(LibraryImporterCheck.Texts(strings, "L", Stopped(1), mayOpen: true)));
    }

    private static List<ImporterRemark> Stopped(int count)
        => [.. Enumerable.Range(1, count).Select(i => new ImporterRemark(
            $"M{i.ToString(CultureInfo.InvariantCulture)} 1.0", FieldCode: null, RegistryCode: null, Fault))];
}
