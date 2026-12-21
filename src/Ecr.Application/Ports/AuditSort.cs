namespace Ecr.Application.Ports;

/// <summary>
/// Порядок сторінок журналів аудиту (вкладки Cell changes / Structure changes / Security events / Workflow events).
/// </summary>
/// <remarks>
/// ⛔ Sorting is ON THE SERVER: sorting one page on the client would be a lie across pages. Every order
/// has a cursor key that ends with <c>Id</c> (stable for identical moments), and the cursor carries the order:
/// a cursor of a different order is rejected with <c>422 err.ECR-REQ-0422.auditCursorSortMismatch</c> instead of being read silently.
///
/// ⚠ The "By user" key is the author's display name (<c>sec.User.DisplayName</c>, a missing author is an empty
/// string), then <c>UserId</c>, then the moment and <c>Id</c>: deterministic even for two people with the same name.
/// </remarks>
public enum AuditSort
{
    /// <summary>Newest first: <c>(ChangedAt DESC, Id DESC)</c> — the default order.</summary>
    ChangedAtDesc = 0,

    /// <summary>Oldest first: <c>(ChangedAt, Id)</c>.</summary>
    ChangedAtAsc = 1,

    /// <summary>By author name A→Z: <c>(name, UserId, ChangedAt, Id)</c>.</summary>
    UserAsc = 2,

    /// <summary>By author name Z→A: all components descending.</summary>
    UserDesc = 3,
}
