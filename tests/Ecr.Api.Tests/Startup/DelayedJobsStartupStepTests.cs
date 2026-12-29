using Ecr.Api.Startup;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Startup;

/// <summary>F347: the database does not answer for long exactly while the postponed jobs are being put back. The start says so and goes on.</summary>
/// <remarks>Mutation: catch only <c>SqlException</c>, as before - the case with the repeats of EF is red.</remarks>
[Collection("SqlServer")]
public sealed class DelayedJobsStartupStepTests(SqlServerFixture sql)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F347")]
    public async Task A_database_that_does_not_answer_does_not_stop_the_start(bool retries)
    {
        var missing = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = $"EcrTest_missing_{Guid.NewGuid():N}" };
        var services = new ServiceCollection();
        services.AddScoped(_ => new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(
            missing.ConnectionString,
            o =>
            {
                if (retries)
                {
                    o.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), errorNumbersToAdd: null);
                }
            }).Options));
        services.AddScoped<QuartzDelayedJobStore>();
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        services.AddSingleton(Substitute.For<IClock>());
        await using var provider = services.BuildServiceProvider();
        var log = new Lines();

        await DelayedJobsStartupStep.RunAsync(provider, log, CancellationToken.None);

        var line = Assert.Single(log.Written);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("the next startup takes them", line.Text, StringComparison.Ordinal);
    }

    private sealed class Lines : ILogger
    {
        public List<(LogLevel Level, string Text)> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Written.Add((logLevel, formatter(state, exception)));
    }
}
