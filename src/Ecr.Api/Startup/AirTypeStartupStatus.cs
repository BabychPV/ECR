// src/Ecr.Api/Startup/AirTypeStartupStatus.cs
namespace Ecr.Api.Startup;

/// <summary>
/// Whether <c>AirTypeStartupStep</c> has to be repeated, and when: at the next sweep after the first failure, then after
/// 1, 3, 7 … minutes, at most an hour apart.
/// </summary>
public sealed class AirTypeStartupStatus
{
    private static readonly TimeSpan LongestPause = TimeSpan.FromHours(1);

    private readonly object gate = new();
    private DateTime? nextAt;

    /// <summary>Failed attempts in a row; 0 - nothing waits.</summary>
    public int Attempts { get; private set; }

    /// <summary>Stores the outcome of an attempt.</summary>
    public void Set(bool failed, DateTime utcNow)
    {
        lock (gate)
        {
            Attempts = failed ? Attempts + 1 : 0;
            var pause = TimeSpan.FromMinutes(Math.Pow(2, Math.Min(Attempts, 7) - 1) - 1);
            nextAt = failed ? utcNow + (pause < LongestPause ? pause : LongestPause) : null;
        }
    }

    /// <summary>Whether the next attempt is due.</summary>
    public bool Due(DateTime utcNow)
    {
        lock (gate)
        {
            return nextAt <= utcNow;
        }
    }
}
