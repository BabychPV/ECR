using Ecr.Application.Ports;

namespace Ecr.Application.Audit;

/// <summary>A page of the log of cell changes.</summary>
/// <param name="Items">The changes.</param>
/// <param name="NextCursor">Cursor of the next page; <c>null</c> - the end.</param>
/// <param name="TotalCount">The number of all changes; <c>null</c> - not counted.</param>
/// <param name="MayMissEntries">Entries of one cell may be missing: the moves of the project leave it open to which column they belong.</param>
public sealed record CellChangePage(IReadOnlyList<CellChangeView> Items, string? NextCursor, int? TotalCount, bool MayMissEntries);
