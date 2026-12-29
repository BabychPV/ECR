// tests/Ecr.Api.Tests/PageOpenCommandsTests.Routes.cs
using System.Net;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class PageOpenCommandsTests
{
    /// <summary>
    /// The queue of a person for whom nothing is waiting costs the same whatever routes of approval the database holds. The routes were read first:
    /// one command more where a route has steps, two more where one belongs to a template.
    /// </summary>
    /// <remarks>Mutation: read the routes in <c>ListMyApprovalQueueHandler</c> before the submitted sheets - both cases are red.</remarks>
    /// <param name="ofTemplate">The route belongs to the template, not only to the project.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "D17")]
    public async Task An_empty_queue_does_not_pay_for_the_routes_of_approval(bool ofTemplate)
    {
        const string url = "/api/v1/me/approval-queue";
        var (first, _) = await SeedAsync(new TestDocumentBuilder(sql.ConnectionString), 1, approved: false).ConfigureAwait(true);
        await using var db = sql.CreateContext();
        var template = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.Id == first.TemplateVersionId).Select(v => v.TemplateId).SingleAsync().ConfigureAwait(true);
        var route = new ApprovalRoute(
            EcrCode.Create($"D17_{Guid.NewGuid():N}"[..20].ToUpperInvariant()), new LocalizedText(new Dictionary<string, string> { ["en"] = "Page open" }),
            first.ProjectId, templateId: ofTemplate ? template : null);
        foreach (var role in await db.Roles.AsNoTracking().OrderBy(r => r.Id).Select(r => r.Id).Take(2).ToListAsync().ConfigureAwait(true))
        {
            route.AddStep(role);
        }

        db.ApprovalRoutes.Add(route);
        await db.SaveChangesAsync().ConfigureAwait(true);
        try
        {
            using var app = new EcrApiFactory(sql, stampCacheSeconds: 300, revisionWindow: TimeSpan.FromMinutes(30));
            using var client = await SignInAsync(app, first.ProjectId).ConfigureAwait(true);
            await OfAsync(client, url).ConfigureAwait(true);
            var (status, commands) = await OfAsync(client, url).ConfigureAwait(true);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(commands.Count is > 0 and <= 4, $"{commands.Count} commands\n{string.Join('\n', commands.Select(Short))}");
        }
        finally
        {
            await db.ApprovalSteps.Where(s => s.ApprovalRouteId == route.Id).ExecuteDeleteAsync().ConfigureAwait(true);
            await db.ApprovalRoutes.Where(r => r.Id == route.Id).ExecuteDeleteAsync().ConfigureAwait(true);
        }
    }
}
