// tests/Ecr.Api.Tests/Security/CorrelationIdOriginTests.cs

using Ecr.Api.Middleware;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Ecr.Api.Tests.Security;

/// <summary>
/// WEB-6 (аудит 2026-12): ідентифікатор кореляції запиту генерує сервер; значення клієнта — лише окреме поле логу.
/// </summary>
/// <remarks>
/// ⛔ Було: заголовок <c>X-Correlation-Id</c> клієнта (після чистки) ставав ідентифікатором запиту — і в
/// <c>aud.SecurityEvent</c>, і в задачах черги, і в тілі помилки. Клієнт вибирав, під яким «нашим» ідентифікатором
/// лягають його дії: міг повторювати чужий (журнал змішував запити різних людей) чи підганяти під пошук розслідувача.
/// Без бази й хоста: лише middleware і журнал-шпигун.
/// </remarks>
public sealed class CorrelationIdOriginTests
{

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Ідентифікатор_запиту_серверний_а_значення_клієнта_окремим_полем()
    {
        var (context, logger, seen) = Arrange("client-abc-123");

        await new CorrelationIdMiddleware(c => { seen.Add((string)c.Items[CorrelationIdMiddleware.ItemKey]!); return Task.CompletedTask; })
            .InvokeAsync(context, logger);

        var id = Assert.Single(seen);
        Assert.Matches("^[0-9a-f]{32}$", id);
        Assert.NotEqual("client-abc-123", id);

        var scope = Assert.Single(logger.Scopes);
        Assert.Equal(id, scope["CorrelationId"]);
        Assert.Equal("client-abc-123", scope[CorrelationIdMiddleware.ClientCorrelationIdField]);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData("ab\r\nINFO forged line", "abINFOforgedline")]
    [InlineData("<script>x</script>", "scriptxscript")]
    public async Task Значення_клієнта_лише_з_безпечних_символів(string header, string expected)
    {
        var (context, logger, _) = Arrange(header);

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(context, logger);

        Assert.Equal(expected, Assert.Single(logger.Scopes)[CorrelationIdMiddleware.ClientCorrelationIdField]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public async Task Довге_значення_клієнта_усікається_до_64()
    {
        var (context, logger, _) = Arrange(new string('a', 500));

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(context, logger);

        Assert.Equal(new string('a', 64), Assert.Single(logger.Scopes)[CorrelationIdMiddleware.ClientCorrelationIdField]);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\r\n!!")]
    public async Task Без_придатного_значення_клієнта_поля_немає(string? header)
    {
        var (context, logger, _) = Arrange(header);

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(context, logger);

        var scope = Assert.Single(logger.Scopes);
        Assert.False(scope.ContainsKey(CorrelationIdMiddleware.ClientCorrelationIdField));
        Assert.Matches("^[0-9a-f]{32}$", (string)scope["CorrelationId"]);
    }

    private static (DefaultHttpContext Context, ScopeLogger Logger, List<string> Seen) Arrange(string? header)
    {
        var context = new DefaultHttpContext();
        if (header is not null)
        {
            context.Request.Headers[CorrelationIdMiddleware.HeaderName] = header;
        }

        return (context, new ScopeLogger(), []);
    }

    private sealed class ScopeLogger : ILogger<CorrelationIdMiddleware>
    {
        public List<IReadOnlyDictionary<string, object>> Scopes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            if (state is IEnumerable<KeyValuePair<string, object>> pairs)
            {
                Scopes.Add(pairs.ToDictionary(p => p.Key, p => p.Value));
            }

            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }
}
