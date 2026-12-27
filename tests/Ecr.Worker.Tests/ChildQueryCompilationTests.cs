// tests/Ecr.Worker.Tests/ChildQueryCompilationTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Ecr.Worker.Child;
using Ecr.Worker.Isolation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Worker.Tests;

/// <summary>
/// F182: a worker child kept about three compiled methods more after every round of jobs. Here the worker of a child takes one job after the
/// other from the queue, two for each document, each document of another project: after the first ones nothing may be compiled anew.
/// The second job of a document asks four queries more, about the results of the first.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "F182")]
public sealed class ChildQueryCompilationTests(SqlServerFixture sql, ITestOutputHelper output) : ChildWorkerTestsBase(sql)
{
    private const int Rounds = 24;
    private const int WarmUp = 8;

    [Fact]
    public async Task A_job_for_another_document_compiles_no_query_anew()
    {
        var documents = new List<TestDocument>();
        for (var i = 0; i < Rounds / 2; i++)
        {
            documents.Add(await DocumentAsync());
        }

        await using var host = ChildHost();
        var worker = new JobWorker(
            host.GetRequiredService<IServiceScopeFactory>(),
            ChildComposition.WorkerOptions(new WorkerPoolOptions()) with
            {
                Role = JobProgressStore.CurrentRole,
                PollInterval = TimeSpan.FromMilliseconds(100),
            },
            host.GetRequiredService<JobQueueSignal>(),
            NullLogger<JobWorker>.Instance);
        using var recorder = new EfCompilationRecorder();
        var (entries, methods) = (new List<int>(), new List<int>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                recorder.Round = round + 1;
                var jobId = await EnqueueAsync<IRecalculationJob>(RecalcOf(documents[round / 2]));
                await WaitForStateAsync(jobId, "Succeeded");
                await using var scope = host.CreateAsyncScope();
                entries.Add(EfCompilationRecorder.CacheEntries(scope.ServiceProvider.GetRequiredService<EcrDbContext>()));
                methods.Add(recorder.DynamicMethodsSoFar);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }

        var later = recorder.From(WarmUp + 1);
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"Queries compiled in each round: {string.Join(' ', Enumerable.Range(1, Rounds).Select(r => recorder.Compilations.Count(c => c.Round == r)))}\nEntries kept after each round: {string.Join(' ', entries)}\nMethods built at run time so far: {string.Join(' ', methods)}\nCompiled after round {WarmUp}:\n{later}");
        output.WriteLine(text);
        Assert.True(later.Length == 0, text);
        Assert.True(entries[^1] == entries[WarmUp - 1], text);
    }

    private ServiceProvider ChildHost()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = Sql.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        ChildComposition.AddChildWorker(services, configuration, new WorkerPoolOptions());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
