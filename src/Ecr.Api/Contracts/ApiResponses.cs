namespace Ecr.Api.Contracts;

/// <summary>
/// Response bodies shared by several controllers.
/// </summary>
/// <remarks>
/// ⚠ The file is not in the <c>05-skeleton.md</c> §1 tree: it appeared from the audit
/// (<c>A7-44</c>).
///
/// ⛔ Fourteen actions returned an <b>anonymous object</b>
/// (<c>return Created(…, new { projectId })</c>). In the OpenAPI schema an empty body
/// stayed in its place, so there was nothing to generate the client type
/// from — and the client described the response with a hand-written literal
/// <c>apiFetch&lt;{ projectId: number }&gt;(…)</c>. This is the same defect as
/// <c>A7-16</c>, <c>A7-32</c>, <c>A7-34</c>…<c>A7-38</c>: the shape lives in two
/// places, and nothing reconciles them. A mistake in a field name breaks nothing here —
/// it simply yields <c>undefined</c> where the compiler promised a number.
///
/// ⚠ Named records, not <c>record struct</c>: in the schema they must be
/// objects with named fields, and the client reads them by exactly those names.
/// </remarks>
/// <param name="JobId">Background job identifier for polling its state.</param>
public sealed record JobAcceptedResponse(string JobId);

/// <summary>
/// ✎ Audit 31.10 (G3): body of "Get from PI now" (<c>POST /sources/{id}/source-events/sync</c>); empty — a regular sync.
/// </summary>
/// <param name="ConfirmRemovals">
/// Confirmation of a bulk delete — the mappings and the candidate count from the job's <c>eventRemovalBlocked.perMap</c>, which the
/// person saw (D-464); <c>null</c> or empty — no confirmation.
/// </param>
public sealed record SourceEventSyncBody(
    IReadOnlyList<Ecr.Application.Integration.SourceEvents.SourceEventRemovalConfirmation>? ConfirmRemovals = null);

/// <summary>Created project.</summary>
/// <param name="ProjectId">Identifier.</param>
public sealed record ProjectIdResponse(int ProjectId);

/// <summary>Created template.</summary>
/// <param name="TemplateId">Identifier.</param>
public sealed record TemplateIdResponse(int TemplateId);

/// <summary>Created template version.</summary>
/// <param name="VersionId">Identifier.</param>
public sealed record VersionIdResponse(int VersionId);

/// <summary>How many roles are now assigned to the user.</summary>
/// <param name="Roles">Count; <c>0</c> — none, the account has no rights.</param>
public sealed record AffectedRolesResponse(int Roles);

/// <summary>How many steps are now in the approval route.</summary>
/// <param name="Steps">Count; <c>0</c> — no route, approval is single-stage.</param>
public sealed record AffectedStepsResponse(int Steps);

/// <summary>Created document.</summary>
/// <param name="DocumentId">Identifier.</param>
public sealed record DocumentIdResponse(long DocumentId);

/// <summary>Created role.</summary>
/// <param name="RoleId">Identifier.</param>
public sealed record RoleIdResponse(int RoleId);

/// <summary>
/// Created user.
/// </summary>
/// <remarks>⛔ Neither the password nor its hash is here and must never be (FR-6.11).</remarks>
/// <param name="UserId">Identifier.</param>
public sealed record UserIdResponse(int UserId);

/// <summary>Created dynamic table row.</summary>
/// <param name="RowKey">Row key; formulas and the audit refer to it.</param>
/// <param name="RecalculationJobId">
/// Formula job of the new row (<c>SHEETNAME()</c> columns); <c>null</c> — no job. The client follows it as
/// <c>recalculationJobId</c> PATCH.
/// </param>
public sealed record RowKeyResponse(string RowKey, string? RecalculationJobId = null);

/// <summary>Deleted dynamic table row (D3).</summary>
/// <param name="RecalculationJobId">Recalculation job queued by the deletion; <c>null</c> — a table without columns.</param>
public sealed record DeleteRowResponse(string? RecalculationJobId);

/// <summary>
/// Started simulation session.
/// </summary>
/// <remarks>
/// ⚠ Carries both the subject and the "read only" flag: the client must
/// show the banner for the whole session (FR-6.16a), and an identifier
/// alone is not enough for that.
/// </remarks>
/// <param name="SessionId">Session; it is also what ends it.</param>
/// <param name="SimulatedForUserId">Whose permissions we are viewing with.</param>
/// <param name="ReadOnly">Always <c>true</c>: any write under simulation is rejected.</param>
public sealed record SimulationSessionResponse(long SessionId, int SimulatedForUserId, bool ReadOnly);

/// <summary>
/// Recalculation accepted into the queue.
/// </summary>
/// <param name="JobId">Job.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period; a recalculation always addresses a document × period pair.</param>
/// <param name="Skipped">
/// ✎ UAT-recalc-ux: APPROVED sheets that the recalculation skips (their data and results do not change,
/// FR-9.17); submitted ones are recalculated and marked. Empty — nothing was skipped.
/// </param>
/// <param name="SkippedTruncated">More were skipped than listed in <paramref name="Skipped"/> (ceiling 200).</param>
/// <param name="NothingToRecalculate">
/// Everything requested for recalculation is approved: the job is NOT queued (<paramref name="JobId"/> is
/// <c>null</c>, response <c>200</c>), the list is in <paramref name="Skipped"/>.
/// </param>
public sealed record RecalculationAcceptedResponse(
    string? JobId, long DocumentId, int PeriodKey,
    IReadOnlyList<Ecr.Application.Calculations.SkippedSheet> Skipped,
    bool SkippedTruncated,
    bool NothingToRecalculate);

/// <summary>
/// Project transfer to a new template version accepted into the queue (D-2 RC15B).
/// </summary>
/// <param name="JobId">Job: <c>GET /jobs/{jobId}</c> gives progress and the summary.</param>
/// <param name="DocumentId">Document the transfer was opened from (its whole project is transferred).</param>
public sealed record MigrationAcceptedResponse(string JobId, long DocumentId);

/// <summary>
/// Recalculation of the WHOLE project accepted into the queue (Q-151).
/// </summary>
/// <param name="JobId">Job.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="PeriodKey">Period; <c>null</c> — the full year, all project documents.</param>
/// <param name="Skipped">
/// ✎ UAT-recalc-ux: APPROVED sheets that the recalculation skips (visible to the reader only); empty — nothing
/// skipped.
/// </param>
/// <param name="SkippedTruncated">More were skipped than listed in <paramref name="Skipped"/> (ceiling 200).</param>
/// <param name="NothingToRecalculate">
/// In the named period everything is approved: the job is NOT queued (<paramref name="JobId"/> — <c>null</c>,
/// response <c>200</c>).
/// </param>
public sealed record ProjectRecalculationAcceptedResponse(
    string? JobId, int ProjectId, int? PeriodKey,
    IReadOnlyList<Ecr.Application.Calculations.SkippedSheet> Skipped,
    bool SkippedTruncated,
    bool NothingToRecalculate);
