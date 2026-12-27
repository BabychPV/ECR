// src/Ecr.Infrastructure/DatabaseClock.cs
using System.Data;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure;

/// <summary>One look at the clock of the database between two looks at the clock of this machine.</summary>
/// <param name="Before">This machine, before the question.</param>
/// <param name="Database">The answer.</param>
/// <param name="After">This machine, after the answer.</param>
public readonly record struct DatabaseClockSample(DateTime Before, DateTime Database, DateTime After);

/// <summary>
/// The clock of the program: the clock of this machine, moved to what the database shows.
/// </summary>
/// <remarks>
/// <para>
/// The API and the recalculation may run on different machines, and "out of date" compares the moment of an edit that one of them wrote
/// with the start of a run that the other wrote. The database is the one clock both can see. Reading it for every edit would cost a
/// command, so only the difference is read, by <see cref="DatabaseClockRefresher"/>.
/// </para>
/// <para>
/// ⚠ Two machines agree as well as the difference is known: about the time of one answer of the database, plus what a clock drifts until
/// the next look. Before the first look it is the clock of the machine.
/// </para>
/// </remarks>
/// <param name="machine">Clock of this machine.</param>
public sealed class DatabaseClock(IClock machine) : IClock
{
    /// <summary>A slower answer says too little about the moment it was given.</summary>
    public static readonly TimeSpan SlowestAnswer = TimeSpan.FromSeconds(1);

    /// <summary>How long the clock stands still instead of going back; a larger step back is taken at once.</summary>
    public static readonly TimeSpan LongestHold = TimeSpan.FromSeconds(5);

    /// <summary>A difference this small is not corrected: on one machine both clocks are the same.</summary>
    private static readonly long Tolerance = TimeSpan.FromMilliseconds(0.5).Ticks;

    private long _offset;
    private long _last;

    /// <inheritdoc />
    /// <remarks>It does not go back when the difference gets smaller: an edit would be stamped before one that was made earlier.</remarks>
    public DateTime UtcNow
    {
        get
        {
            var now = machine.UtcNow.Ticks + Interlocked.Read(ref _offset);
            while (true)
            {
                var last = Interlocked.Read(ref _last);
                if (now <= last && last - now <= LongestHold.Ticks)
                {
                    return new DateTime(last, DateTimeKind.Utc);
                }

                if (Interlocked.CompareExchange(ref _last, now, last) == last)
                {
                    return new DateTime(now, DateTimeKind.Utc);
                }
            }
        }
    }

    /// <summary>What the clock of this machine shows, without the difference: a sample is taken with it.</summary>
    public DateTime MachineUtcNow => machine.UtcNow;

    /// <summary>How far the database is ahead of this machine; negative - behind.</summary>
    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offset));

    /// <summary>Takes the difference from samples made one after another.</summary>
    /// <param name="samples">Samples. Slow ones are left out.</param>
    /// <returns><c>false</c> - they say nothing (all slow, or a clock was set meanwhile); the difference stays as it was.</returns>
    /// <remarks>
    /// The database read its clock somewhere between the two looks, so each sample gives the least and the largest possible difference, and
    /// the true one is within all of them. The known difference stays while it is possible: a slow network does not move the clock.
    /// </remarks>
    public bool Observe(IReadOnlyCollection<DatabaseClockSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var least = long.MinValue;
        var largest = long.MaxValue;
        var used = false;
        foreach (var sample in samples)
        {
            if (sample.After < sample.Before || sample.After - sample.Before > SlowestAnswer)
            {
                continue;
            }

            least = Math.Max(least, sample.Database.Ticks - sample.After.Ticks);
            largest = Math.Min(largest, sample.Database.Ticks - sample.Before.Ticks);
            used = true;
        }

        if (!used || least - Tolerance > largest + Tolerance)
        {
            return false;
        }

        var known = Interlocked.Read(ref _offset);
        if (known < least - Tolerance || known > largest + Tolerance)
        {
            Interlocked.Exchange(ref _offset, least + ((largest - least) / 2));
        }

        return true;
    }
}

/// <summary>Reads the clock of the database for <see cref="DatabaseClock"/>: before the program takes work, then every <see cref="Interval"/>.</summary>
/// <remarks>
/// Cost: <see cref="Answers"/> commands without a table every <see cref="Interval"/> for a process; nothing for a request, an edit or a run.
/// Without an answer the clock goes on with the difference it knows.
/// </remarks>
public sealed partial class DatabaseClockRefresher(
    DatabaseClock clock, IServiceScopeFactory scopes, ILogger<DatabaseClockRefresher> logger) : BackgroundService
{
    /// <summary>Time between two looks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Answers taken in one look: the quickest of them decides.</summary>
    public const int Answers = 3;

    /// <summary>A database that does not answer must not hold the start of the program.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The clock of the server may move in steps of up to 16 ms (Windows), so the answer is given right after a step. The number of turns is
    /// a stop for a clock that stands still.
    /// </summary>
    private const string RightAfterAStep = """
        DECLARE @first datetime2(7) = SYSUTCDATETIME(), @now datetime2(7) = SYSUTCDATETIME(), @turn int = 0;
        WHILE @now = @first AND @turn < 200000
            SELECT @now = SYSUTCDATETIME(), @turn = @turn + 1;
        SELECT @now;
        """;

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One look at the clock of the database. A failure is logged, not thrown.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            var known = clock.Offset;
            if (!clock.Observe(await ReadAsync(ct).ConfigureAwait(false)))
            {
                LogNoAnswer(logger);
                return;
            }

            var offset = clock.Offset;
            if (offset != known)
            {
                LogMoved(logger, offset.TotalMilliseconds);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // a background service does not stop because the database is away for a moment
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogFailed(logger, ex);
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // the program stops
        }
    }

    private async Task<IReadOnlyCollection<DatabaseClockSample>> ReadAsync(CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(Patience);

        var samples = new List<DatabaseClockSample>(Answers);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var database = scope.ServiceProvider.GetRequiredService<EcrDbContext>().Database;
            await database.OpenConnectionAsync(patience.Token).ConfigureAwait(false);
            var command = database.GetDbConnection().CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandType = CommandType.Text;
                command.CommandText = RightAfterAStep;
                for (var answer = 0; answer < Answers; answer++)
                {
                    var before = clock.MachineUtcNow;
                    var now = (DateTime)(await command.ExecuteScalarAsync(patience.Token).ConfigureAwait(false))!;
                    samples.Add(new DatabaseClockSample(before, DateTime.SpecifyKind(now, DateTimeKind.Utc), clock.MachineUtcNow));
                }
            }
        }

        return samples;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "The clock of the database differs from the clock of this machine by {OffsetMs} ms; the program follows the database.")]
    private static partial void LogMoved(ILogger logger, double offsetMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The clock of the database answered too slowly; the known difference stays.")]
    private static partial void LogNoAnswer(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the clock of the database; the known difference stays.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
