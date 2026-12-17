// tests/Ecr.Api.Tests/DataSourcesControllerTests.Delete.cs
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Sources.Deletion;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class DataSourcesControllerTests
{
    /// <summary>
    /// fx-delayed-job-overflow, AC-0 (b85, тестувальник): видалення з'єднання з кошиком за замовчуванням (30 діб) на
    /// черзі в базі (<c>Jobs:Queue:Mode = Database</c>, як на live) — <c>202</c>, запис кошика й задача стирання з
    /// <c>AvailableAt</c> через 30 діб. Доти — <c>500 ECR-SYS-0500</c>: <c>OverflowException</c> на
    /// <c>checked((int)delay.TotalMilliseconds)</c> у <c>DbJobQueue</c> (30 діб ≈ 2,59·10⁹ мс &gt; int.MaxValue).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-0")]
    public async Task Видалення_зєднання_з_кошиком_за_замовчуванням_202_кошик_і_задача_стирання_через_30_діб()
    {
        using var root = new EcrApiFactory(sql);
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Jobs:Queue:Mode", "Database"));
        var code = $"PD{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        using var appClient = await SignedInAsync(
            () => app.CreateClient(), () => root.ErrorsText, "Integration.Manage", "Integration.View").ConfigureAwait(true);

        var created = await appClient.PostAsJsonAsync(Sources, Body(code)).ConfigureAwait(true);
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {root.ErrorsText}");
        var id = (await BodyAsync(created, null).ConfigureAwait(true)).GetProperty("id").GetInt32();

        var impactResponse = await appClient.GetAsync(At($"{id}/delete-impact")).ConfigureAwait(true);
        Assert.True(impactResponse.StatusCode == HttpStatusCode.OK, $"{impactResponse.StatusCode}: {root.ErrorsText}");
        var impact = await BodyAsync(impactResponse, null).ConfigureAwait(true);
        Assert.Equal(SourceDeletionPolicy.DefaultRetentionDays, impact.GetProperty("retentionDays").GetInt32());

        using var delete = new HttpRequestMessage(HttpMethod.Delete, At(id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        {
            Content = JsonContent.Create(new
            {
                confirmName = impact.GetProperty("name").GetString(),
                reason = "AC-0 fx-delayed-job-overflow",
                impactHash = impact.GetProperty("impactHash").GetString(),
            }),
        };
        delete.Headers.TryAddWithoutValidation(HeaderNames.IfMatch, impactResponse.Headers.ETag!.Tag);
        var started = DateTime.UtcNow;

        var response = await appClient.SendAsync(delete).ConfigureAwait(true);

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync().ConfigureAwait(true)}\n{root.ErrorsText}");
        var accepted = await BodyAsync(response, null).ConfigureAwait(true);
        var deletionId = accepted.GetProperty("deletionId").GetInt32();
        var jobId = accepted.GetProperty("jobId").GetString();

        await using var db = NewDb();
        var trash = await db.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId).ConfigureAwait(true);
        Assert.Equal(jobId, trash.JobId);
        var job = await db.JobProgresses.AsNoTracking().SingleAsync(j => j.JobId == jobId).ConfigureAwait(true);
        Assert.Equal("Queued", job.State);
        Assert.NotNull(job.AvailableAt);
        var retention = TimeSpan.FromDays(SourceDeletionPolicy.DefaultRetentionDays);
        Assert.InRange(job.AvailableAt.Value, started + retention - TimeSpan.FromMinutes(2), DateTime.UtcNow + retention + TimeSpan.FromMinutes(2));
    }
}
