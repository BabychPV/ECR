// src/Ecr.Infrastructure/Caching/MonthMoveMemory.cs
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Caching;

/// <summary>A pair of a move from "a copy for each month" to months in columns.</summary>
/// <param name="ColumnDefId">Column before the move; <c>0</c> - only says that there was a move.</param>
/// <param name="Month">Month.</param>
/// <param name="MonthColumnId">Its column after the move.</param>
public sealed record MonthMove(int ColumnDefId, int Month, int MonthColumnId);

/// <summary>
/// Where the months of a project went when it moved to months in columns, read from the event of the move (<c>EntriesUnderCodesOfToday</c>). The table of
/// the events has no index for it, so the read grows with everything it holds, sign-ins too; the answer cannot change while the project is on the same
/// version of the template.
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
    /// <param name="versionId">Version of the template its tables are on.</param>
    public IReadOnlyList<MonthMove>? Find(int projectId, int versionId)
        => _kept.TryGetValue((projectId, versionId), out IReadOnlyList<MonthMove>? moves) ? moves : null;

    /// <summary>Remembers the moves of a project.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="versionId">Version of the template its tables are on.</param>
    /// <param name="moves">Moves.</param>
    public void Keep(int projectId, int versionId, IReadOnlyList<MonthMove> moves)
    {
        ArgumentNullException.ThrowIfNull(moves);
        _kept.Set(
            (projectId, versionId), moves, new MemoryCacheEntryOptions { Size = moves.Count + Overhead, AbsoluteExpirationRelativeToNow = Lifetime });
    }

    /// <inheritdoc />
    public void Dispose() => _kept.Dispose();
}
