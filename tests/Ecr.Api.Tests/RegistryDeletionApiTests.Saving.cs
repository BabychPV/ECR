using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Registries.Deletion;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class RegistryDeletionApiTests
{
    /// <summary>
    /// F424: a person saves a record while the registry is being archived. The save waits, then says that the registry was changed, and nothing
    /// is written; the next try says that it is archived.
    /// </summary>
    /// <remarks>Mutation: in <c>RegistryDeletionStore.SetArchivedAsync</c> leave the version as it is - the record gets into the archived registry.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F424")]
    public async Task A_save_during_the_archiving_waits_and_is_refused()
    {
        var target = await AddRegistryAsync("RS", entries: 1);
        var user = await AddUserAsync(RegistryDeletionHandler.Permission, "Registry.View", "Registry.EditData");
        using var app = new EcrApiFactory(sql);
        using var client = await SignedInAsync(app, user.Name);

        await using var db = Context();
        await using var archiving = await db.Database.BeginTransactionAsync();
        var store = new RegistryDeletionStore(db);
        Assert.NotNull(await store.ReadFactsAsync(target.Code, lockForChange: true, default));
        var spid = ((SqlConnection)db.Database.GetDbConnection()).ServerProcessId;

        var save = SaveAsync();
        var waits = false;
        for (var i = 0; i < 1200 && !waits && !save.IsCompleted; i++)
        {
            await using var probe = Context();
            waits = (await probe.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = {spid}")
                .ToListAsync()).Single() > 0;
            await Task.Delay(50);
        }

        await store.SetArchivedAsync(target.Id, archived: true, default);
        await archiving.CommitAsync();

        await AssertProblemAsync(await save, HttpStatusCode.Conflict, "err.ECR-REG-0409.definitionChanged", app);
        Assert.True(waits, "The save did not wait for the archiving.");
        await using (var check = Context())
        {
            Assert.Equal(1, await check.RegistryEntries.CountAsync(e => e.RegistryDefId == target.Id));
        }

        await AssertProblemAsync(await SaveAsync(), HttpStatusCode.Conflict, "err.ECR-REG-0409.registryArchived", app);

        Task<HttpResponseMessage> SaveAsync() => client.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{target.Code}/entries", UriKind.Relative),
            new
            {
                id = (long?)null, registryDefId = target.Id, code = "NEW1", display = new { values = new Dictionary<string, string> { ["en"] = "new" } },
                parentEntryId = (long?)null, values = new Dictionary<string, object?>(),
            });
    }
}
