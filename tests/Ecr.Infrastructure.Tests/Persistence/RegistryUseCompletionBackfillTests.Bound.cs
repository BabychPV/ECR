using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A methodology gets another table after it was published: a new template version, or a binding saved by hand.</summary>
public sealed partial class RegistryUseCompletionBackfillTests
{
    /// <summary>
    /// The lookup column of the new table brings a registry nobody recorded. The reading adds it, leaves the place of the start where it was,
    /// and a second reading adds nothing.
    /// </summary>
    [Fact]
    public async Task Table_bound_after_the_publication_brings_its_registries()
    {
        var registry = await RegistryAsync("R");
        var unrelated = await MethodologyAsync("U", $"REGCOUNT('{registry.Code}')", document: null);
        var document = await _builder.BuildAsync();
        var lookup = await LookupColumnAsync(document, registry);
        var version = await MethodologyAsync("M", $"REGFIELD(@{lookup}, 'RATE')", document: null);
        Assert.Equal(0, await RunAsync([], [version]));
        Assert.Empty(await UsesAsync(0, version));

        await using var db = _builder.CreateContext();
        var methodology = await db.MethodologyVersions.Where(v => v.Id == version).Select(v => v.MethodologyId).SingleAsync();
        db.CalculationBindings.Add(new CalculationBinding(document.TableDefId, document.ColumnDefIds[2], methodology, "OUT", "{}"));
        await db.SaveChangesAsync();

        Assert.Equal(1, await Backfill(db, [], []).RefreshBoundAsync(document.TemplateVersionId, CancellationToken.None));
        Assert.Equal(registry.Id, Assert.Single(await UsesAsync(0, version)).Registry);
        Assert.Empty(await UsesAsync(0, unrelated));
        Assert.Equal((true, version), ((await StateAsync()).Done, (await StateAsync()).Methodologies.LastId));
        Assert.Equal(0, await Backfill(db, [], []).RefreshBoundAsync(document.TemplateVersionId, CancellationToken.None));
    }

    /// <summary>The work of a start is going on: nothing is read, and the job has to come again.</summary>
    [Fact]
    public async Task Reading_waits_for_the_work_of_a_start()
    {
        var registry = await RegistryAsync("N");
        var document = await _builder.BuildAsync();
        var version = await MethodologyAsync("M", $"REGCOUNT('{registry.Code}')", document);
        int? meanwhile = -1;

        await RunAsync([], [version], async () =>
        {
            await using var other = _builder.CreateContext();
            meanwhile = await Backfill(other, [], []).RefreshBoundAsync(document.TemplateVersionId, CancellationToken.None);
        });

        Assert.Null(meanwhile);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("{\"templateVersionId\":7}", 7)]
    [InlineData("{}", null)]
    public void Job_knows_its_occasion_by_the_payload(string? payload, int? templateVersion)
        => Assert.Equal(templateVersion, RegistryUseCompletionJob.Parse(payload)?.TemplateVersionId);

    [Fact]
    public void Task_given_as_an_object_is_taken()
        => Assert.Equal(7, RegistryUseCompletionJob.Parse(new RegistryUseTask(7))?.TemplateVersionId);
}
