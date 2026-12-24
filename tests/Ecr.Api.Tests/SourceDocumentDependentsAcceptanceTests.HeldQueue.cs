using System.Net.Http.Json;
using Ecr.Application.Calculations.Sources;
using Ecr.Domain.Entities.Configuration;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-memory-queue-pending: a source is read in another state from now on, and its dependents are recalculated by a job that the queue in
/// memory gets after the commit.
/// </summary>
public sealed partial class SourceDocumentDependentsAcceptanceTests
{
    [Theory]
    [InlineData(HeldEnqueue.End.Queued)]
    [InlineData(HeldEnqueue.End.Failed)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-pending")]
    public async Task Another_state_of_the_source_holds_its_dependents_until_they_are_recalculated(HeldEnqueue.End end)
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        await using (var db = s.Builder.CreateContext())
        {
            await db.Templates.Where(t => t.Id == s.SourceTemplateId)
                .ExecuteUpdateAsync(t => t.SetProperty(x => x.SourceState, DocumentSourceState.ApprovedOnly)).ConfigureAwait(true);
        }

        var gate = new HeldEnqueue.Gate();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => HeldEnqueue.Register(services, gate) };
        using var admin = await SystemHealthControllerTests.SignedInAsync(sql, app, SwitchDocumentSourceStateHandler.Permission)
            .ConfigureAwait(true);

        await HeldEnqueue.AssertHoldsAsync(
            app, gate, end, $"src-t{s.SourceTemplateId}-", (s.Consumer.DocumentId, PeriodKeyValue),
            ct => admin.PutAsJsonAsync(
                new Uri($"/api/v1/document-sources/{s.SourceTemplateId}/source-state", UriKind.Relative), new { sourceState = "any" }, ct))
            .ConfigureAwait(true);
    }
}
