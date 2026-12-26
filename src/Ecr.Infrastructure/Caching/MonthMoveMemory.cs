// src/Ecr.Infrastructure/Caching/MonthMoveMemory.cs
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Caching;

/// <summary>A pair of a move from "a copy for each month" to months in columns.</summary>
/// <param name="ColumnDefId">Column before the move; <c>0</c> - only says that there was a move.</param>
/// <param name="Month">Month.</param>
/// <param name="MonthColumnId">Its column after the move.</param>
public sealed record MonthMove(int ColumnDefId, int Month, int MonthColumnId);

/// <summary>The moves of a project as they were read.</summary>
/// <param name="ReadAt">When (UTC); the events since then are read each time.</param>
/// <param name="Moves">Their pairs.</param>
public sealed record MonthMovesRead(DateTime ReadAt, IReadOnlyList<MonthMove> Moves);

/// <summary>
/// Where the months of a project went when it moved to months in columns, read from the event of the move (<c>EntriesUnderCodesOfToday</c>). The table of
/// the events has no index for it, so reading all of it grows with everything it holds, sign-ins too. Events are never changed or deleted by the
/// application, so only those after <see cref="MonthMovesRead.ReadAt"/> have to be read again.
/// </summary>
/// <remarks>⛔ Own storage with a limit: the oldest answers go when <see cref="MaxPairs"/> are held.</remarks>
public sealed class MonthMoveMemory : IDisposable
{
    /// <summary>Pairs held at most, some 5 MB; a large template has about 5,000.</summary>
    public const int MaxPairs = 200_000;

    /// <summary>What an answer without pairs counts for.</summary>
    private const int Overhead = 20;

    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private readonly MemoryCache _kept = new(new MemoryCacheOptions { SizeLimit = MaxPairs });

    /// <summary>The remembered moves; <c>null</c> - not asked yet.</summary>
    /// <param name="projectId">Project.</param>
    public MonthMovesRead? Find(int projectId) => _kept.TryGetValue(projectId, out MonthMovesRead? read) ? read : null;

    /// <summary>Remembers the moves of a project.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="read">Its moves.</param>
    public void Keep(int projectId, MonthMovesRead read)
    {
        ArgumentNullException.ThrowIfNull(read);
        _kept.Set(projectId, read, new MemoryCacheEntryOptions { Size = read.Moves.Count + Overhead, AbsoluteExpirationRelativeToNow = Lifetime });
    }

    /// <inheritdoc />
    public void Dispose() => _kept.Dispose();
}
