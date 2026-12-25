using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F27: the changes are read once for all documents of a night, and every document is answered from its own moment.</summary>
public sealed partial class NightlyDependentDocumentsTests
{
    /// <summary>One document depends on what changed. The others are of one template, or have a template and a methodology each.</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("registry entry")]
    [InlineData("methodology version")]
    public async Task Commands_of_a_night_grow_neither_with_documents_nor_with_templates(string change)
    {
        var counter = new DbCommandCounter();
        await using var w = await WorldAsync(counter);
        var registry = await w.RegistryAsync("OWN");
        var bound = await w.BoundAsync();
        await w.UseAsync(bound, registry, "F1");
        var templates = new List<TestDocument>();
        for (var i = 1; i < 10; i++)
        {
            templates.Add(await new TestDocumentBuilder(sql.ConnectionString).BuildAsync());
        }

        await w.OthersReadAsync(templates, await w.RegistryAsync("OTHER"));
        List<TestDocument> documents = [templates[0], .. await w.MoreDocumentsAsync(templates[0], 38)];
        if (change == "registry entry")
        {
            await w.ChangeAsync(registry, "data");
            await w.ChangeAsync(registry, "entry");
        }
        else if (change == "methodology version")
        {
            await w.PublicationAsync("calc.MethodologyVersion", bound);
        }

        async Task<int> CommandsAsync(IReadOnlyList<TestDocument> others)
        {
            counter.Tally.Reset();
            var reasons = await w.ReasonsAsync(others);
            var commands = counter.Tally.Snapshot().Total;
            Assert.Equal(others.Count + 1, reasons.Count);
            Assert.Equal(change != "nothing", reasons[0] is not null);
            Assert.All(reasons.Skip(1), r => Assert.Null(r));
            return commands;
        }

        var two = await CommandsAsync([documents[0]]);
        var forty = await CommandsAsync(documents);
        var tenOfTwoTemplates = await CommandsAsync([.. documents.Take(9)]);
        var tenOfTenTemplates = await CommandsAsync(templates);
        output.WriteLine(
            $"{change}: commands of 2 documents {two}, of 40 {forty}; of 10 with 2 templates {tenOfTwoTemplates}, with 10 {tenOfTenTemplates}");

        Assert.Equal(two, forty);
        Assert.Equal(tenOfTwoTemplates, tenOfTenTemplates);
    }

    /// <summary>
    /// The journal is read from the oldest moment of the night. A document whose moment is later than the change is not woken by it, whatever
    /// the order of the documents.
    /// </summary>
    [Theory]
    [InlineData("data", NightlyReason.Registry)]
    [InlineData("entry", NightlyReason.Configuration)]
    [InlineData("csv import", NightlyReason.Configuration)]
    [InlineData("methodology", NightlyReason.Publication)]
    [InlineData("template", NightlyReason.Publication)]
    [InlineData("binding", NightlyReason.Configuration)]
    [InlineData("row filter", NightlyReason.Configuration)]
    [InlineData("package", NightlyReason.Configuration)]
    [InlineData("own structure", NightlyReason.Configuration)]
    [InlineData("structure of another version", null)]
    [InlineData("own cells", NightlyReason.Document)]
    public async Task Every_document_of_a_night_is_answered_from_its_own_moment(string change, NightlyReason? expected)
    {
        await using var w = await WorldAsync();
        var registry = await w.RegistryAsync("OWN");
        var bound = await w.BoundAsync();
        await w.UseAsync(bound, registry, "F1");
        await w.OthersReadAsync([], registry);
        await (change switch
        {
            "data" or "entry" or "csv import" => w.ChangeAsync(registry, change),
            "methodology" => w.PublicationAsync("calc.MethodologyVersion", bound),
            "own structure" => w.StructureOfVersionAsync(own: true),
            "structure of another version" => w.StructureOfVersionAsync(own: false),
            _ => w.OtherChangeAsync(change),
        });

        var later = Changed.AddHours(1);

        Assert.Equal([expected, null, expected], await w.ReasonsSinceAsync(Since, later, Changed));
        Assert.Equal([null, expected], await w.ReasonsSinceAsync(later, Since));
        Assert.Equal([null], await w.ReasonsSinceAsync(later));
    }

    /// <summary>More documents than one statement asks about: the next ones are asked again, none is left out and none gets another's answer.</summary>
    [Fact]
    public async Task Documents_above_one_portion_are_all_answered()
    {
        await using var w = await WorldAsync();
        var registry = await w.RegistryAsync("OWN");
        await w.UseAsync(await w.BoundAsync(), registry, "F1");
        await w.OthersReadAsync([], registry);
        await w.ChangeAsync(registry, "data");
        var later = Changed.AddHours(1);

        var reasons = await w.ReasonsInPortionsAsync(3, later, later, Since, later, Since, Since, later);

        Assert.Equal(
            [null, null, NightlyReason.Registry, null, NightlyReason.Registry, NightlyReason.Registry, null],
            reasons);
    }

    private sealed partial class World
    {
        /// <summary>The document of the world asked several times in one night, each time from another moment.</summary>
        public Task<IReadOnlyList<NightlyReason?>> ReasonsSinceAsync(params DateTime[] moments)
            => ReasonsInPortionsAsync(NightlyPassChanges.DocumentsAtOnce, moments);

        public Task<IReadOnlyList<NightlyReason?>> ReasonsInPortionsAsync(int documentsAtOnce, params DateTime[] moments)
            => NightlyPassChanges.FirstChangesAsync(
                db,
                [.. moments.Select(
                    since => new NightlyInputProbe(document.ProjectId, document.DocumentId, since, [document.TemplateVersionId], []))],
                CancellationToken.None,
                documentsAtOnce);

        /// <summary>A formula of a template version changed: of the document, or of another one.</summary>
        public Task<int> StructureOfVersionAsync(bool own)
            => db.Database.ExecuteSqlAsync($"""
                INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId)
                VALUES ({Changed}, {(own ? document : source).TemplateVersionId}, N'FormulaDef', 1, 0, N'Update', 1)
                """);
    }
}
