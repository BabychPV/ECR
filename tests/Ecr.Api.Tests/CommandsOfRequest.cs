using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Ecr.TestKit;

namespace Ecr.Api.Tests;

/// <summary>
/// The commands one request sends, by their text. The work in the background runs in this process too and is not counted.
/// </summary>
/// <remarks><c>app.Server.PreserveExecutionContext = true</c> is needed, set before the client is made: it takes the setting then.</remarks>
internal sealed class CommandsOfRequest : IDisposable
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();
    private readonly ConcurrentQueue<string> _sent = new();
    private readonly SqlClientCommandCounter _counter;

    public CommandsOfRequest()
        => _counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            // A setting of the system is read again when its copy is old: that depends on the clock, not on what the request asks for.
            if (command.CommandText.Contains("sys_ecr.SystemSetting", StringComparison.Ordinal))
            {
                return false;
            }

            _sent.Enqueue(command.CommandText);
            return true;
        });

    public async Task<IReadOnlyList<string>> OfAsync(Func<Task> request)
    {
        _sent.Clear();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await request();
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        return [.. _sent];
    }

    /// <summary>Fails with the names of the commands there are more of.</summary>
    public void AssertSame(IReadOnlyList<string> few, IReadOnlyList<string> many)
    {
        _counter.AssertObserved();
        Xunit.Assert.NotEmpty(few);
        var more = many.CountBy(c => c).Where(c => c.Value > few.Count(t => t == c.Key)).Select(c => $"{c.Value} x {c.Key}");
        Xunit.Assert.True(few.Count == many.Count, $"Few: {few.Count} commands, many: {many.Count}. More of: {string.Join(" | ", more)}");
    }

    public void Dispose() => _counter.Dispose();
}
