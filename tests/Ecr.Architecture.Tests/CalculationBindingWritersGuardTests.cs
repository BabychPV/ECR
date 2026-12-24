using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A binding gives a methodology a table, and with it the registries of the lookup columns of that table. Whoever makes a binding take effect
/// has the methodology read again (<c>RegistryUseTask.QueueAsync</c>); otherwise a change of such a registry marks no month until the
/// methodology is published once more. Every place that creates a binding is decided on here.
/// </summary>
/// <remarks>Mutation: create a binding in another file, or remove the call from the publication of a template version - red.</remarks>
[Trait("Requirement", "fx-registry-use-complete")]
public sealed partial class CalculationBindingWritersGuardTests
{
    private static readonly Dictionary<string, string> Writers = new(StringComparer.Ordinal)
    {
        ["/Calculations/MethodologyAuthoringHandlers.cs"] = "saves one binding: asks for the reading itself when the version is published",
        ["/Calculations/Scripting/ScriptMaterializer.cs"] = "publishes the methodology: works its registries out with the new tables",
        ["/Persistence/TemplatePackageDraftWriter.cs"] = "writes a draft: its publication asks for the reading",
        ["/Persistence/TemplateVersionStore.cs"] = "copies into a draft: its publication asks for the reading",
        ["/Templates/TemplateOutputConnector.cs"] = "connects within the publication of a template version, which asks for the reading",
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_writer_of_a_binding_is_decided_on()
    {
        var files = SourceTree.Production("Ecr.Application").Concat(SourceTree.Production("Ecr.Infrastructure")).ToList();
        string Code(string end) => string.Join('\n', files.Single(f => f.Path.EndsWith(end, StringComparison.Ordinal)).CodeLines().Select(l => l.Text));

        var writers = files
            .Where(f => f.CodeLines().Any(l => Create().IsMatch(l.Text)))
            .Select(f => f.Path)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(Writers.Count, writers.Count);
        Assert.All(writers, w => Assert.Contains(Writers.Keys, k => w.EndsWith(k, StringComparison.Ordinal)));
        Assert.Contains("RegistryUseTask.QueueAsync(", Code("/Templates/PublishTemplateVersionHandler.cs"), StringComparison.Ordinal);
        Assert.Contains("RegistryUseTask.QueueAsync(", Code("/Calculations/MethodologyAuthoringHandlers.cs"), StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\bnew CalculationBinding\(|INSERT\s+(INTO\s+)?cfg\.CalculationBinding\b")]
    private static partial Regex Create();
}
