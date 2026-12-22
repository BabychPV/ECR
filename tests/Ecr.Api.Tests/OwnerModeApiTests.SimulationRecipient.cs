// tests/Ecr.Api.Tests/OwnerModeApiTests.SimulationRecipient.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class OwnerModeApiTests
{
    /// <summary>
    /// «View as» gives exactly the access of a real login: in an OwnerScoped project a recipient of an edit assignment
    /// from the active owner opens the document and sees it in the list, both on a real login and under the administrator's
    /// simulation of that recipient.
    /// </summary>
    /// <remarks>
    /// Defect: the simulation profile was built by hand without <c>HasDocumentParticipations</c> (default <c>false</c>),
    /// so the recipient path refused the document (404) and the list was empty only under simulation.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-A")]
    public async Task View_as_recipient_of_edit_assignment_sees_the_document_like_a_real_login()
    {
        var s = await ArrangeAsync().ConfigureAwait(true);
        Person viewer;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            // Only the right to simulate: everything the session sees must come from the subject.
            viewer = await PersonAsync(db, s.ProjectId, "omq", null, "Security.Simulate").ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var admin = await SignedInAsync(app, s.Admin).ConfigureAwait(true);
        using var owner = await SignedInAsync(app, s.Owner).ConfigureAwait(true);
        using var recipient = await SignedInAsync(app, s.Executor).ConfigureAwait(true);
        using var simulating = await SignedInAsync(app, viewer).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, (await SetModeAsync(admin, s, "OwnerScoped").ConfigureAwait(true)).StatusCode);
        await JsonAsync(
            await owner.PostAsJsonAsync(Assignments(s), Body(s, s.Executor.Id)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);

        // Real login of the recipient: the reference the simulation must reproduce.
        var real = await JsonAsync(await recipient.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal("Participant", real.GetProperty("myAccess").GetString());
        Assert.Equal([s.DocumentId], await ListedAsync(recipient, s, app).ConfigureAwait(true));

        // An administrator with the simulation right views the system as the recipient.
        await JsonAsync(
            await simulating.PostAsJsonAsync(
                new Uri("/api/v1/security/simulation", UriKind.Relative),
                new { subjectUserId = s.Executor.Id, reason = "view as recipient" }).ConfigureAwait(true),
            HttpStatusCode.Created, app).ConfigureAwait(true);

        var simulated = await JsonAsync(await simulating.GetAsync(Card(s)).ConfigureAwait(true), HttpStatusCode.OK, app).ConfigureAwait(true);
        Assert.Equal(real.GetProperty("myAccess").GetString(), simulated.GetProperty("myAccess").GetString());
        Assert.Equal([s.DocumentId], await ListedAsync(simulating, s, app).ConfigureAwait(true));
    }
}
