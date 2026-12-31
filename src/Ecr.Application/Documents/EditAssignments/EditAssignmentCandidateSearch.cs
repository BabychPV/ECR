// src/Ecr.Application/Documents/EditAssignments/EditAssignmentCandidateSearch.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;

namespace Ecr.Application.Documents.EditAssignments;

/// <summary>
/// Active people by a part of the name, for a choice in a document or a project. Who chooses is checked by the caller. At least two characters, at most
/// <see cref="MaxResults"/> people, names only.
/// </summary>
internal static class EditAssignmentCandidateSearch
{
    /// <summary>The most people in one answer.</summary>
    public const int MaxResults = 20;

    /// <summary>The shortest question.</summary>
    public const int MinQueryLength = 2;

    private const int PageSize = 60;

    private const int MaxPages = 10;

    /// <summary>Finds people.</summary>
    /// <param name="store">Accounts.</param>
    /// <param name="query">A part of the name.</param>
    /// <param name="without">Who cannot be chosen.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<EditAssignmentCandidatesDto> FindAsync(
        IEditAssignmentManagementStore store, string? query, IReadOnlyCollection<int> without, CancellationToken ct)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q) || q.Length < MinQueryLength)
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentQueryTooShort", "The query must contain at least two characters.");
        }

        var result = new List<EditAssignmentCandidateDto>();

        // One more than is given tells that the answer is a part; so does the last page when others follow it.
        var pagesOver = true;
        for (var page = 0; page < MaxPages; page++)
        {
            var batch = await store.SearchCandidatesAsync(q, page * PageSize, PageSize, ct).ConfigureAwait(false);
            foreach (var u in batch.Where(u => u.IsActive && !without.Contains(u.Id)))
            {
                if (result.Count == MaxResults)
                {
                    return new EditAssignmentCandidatesDto(result, ListPart.Open(MaxResults, more: true));
                }

                result.Add(new EditAssignmentCandidateDto(u.Id, u.DisplayName));
            }

            if (batch.Count < PageSize)
            {
                pagesOver = false;
                break;
            }
        }

        return new EditAssignmentCandidatesDto(result, ListPart.Open(result.Count, pagesOver));
    }
}
