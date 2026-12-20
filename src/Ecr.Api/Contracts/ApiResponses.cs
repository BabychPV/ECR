namespace Ecr.Api.Contracts;

/// <summary>
/// Тіла відповідей, спільні для кількох контролерів.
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
/// <param name="JobId">Ідентифікатор фонової задачі для опитування стану.</param>
public sealed record JobAcceptedResponse(string JobId);

/// <summary>
/// ✎ Аудит 31.10 (G3): тіло «Отримати з PI зараз» (<c>POST /sources/{id}/source-events/sync</c>); порожнє — звичайний синк.
/// </summary>
/// <param name="ConfirmRemovals">
/// Підтвердження масового видалення — мапінги й кількість кандидатів із <c>eventRemovalBlocked.perMap</c> задачі, яку
/// людина бачила (D-464); <c>null</c> чи порожньо — без підтвердження.
/// </param>
public sealed record SourceEventSyncBody(
    IReadOnlyList<Ecr.Application.Integration.SourceEvents.SourceEventRemovalConfirmation>? ConfirmRemovals = null);

/// <summary>Created project.</summary>
/// <param name="ProjectId">Identifier.</param>
public sealed record ProjectIdResponse(int ProjectId);

/// <summary>Created template.</summary>
/// <param name="TemplateId">Identifier.</param>
public sealed record TemplateIdResponse(int TemplateId);

/// <summary>Створена версія шаблону.</summary>
/// <param name="VersionId">Ідентифікатор.</param>
public sealed record VersionIdResponse(int VersionId);

/// <summary>Скільки ролей тепер призначено користувачеві.</summary>
/// <param name="Roles">Кількість; <c>0</c> — жодної, обліковий запис безправний.</param>
public sealed record AffectedRolesResponse(int Roles);

/// <summary>Скільки кроків тепер у маршруті погодження.</summary>
/// <param name="Steps">Кількість; <c>0</c> — маршруту немає, затвердження одноетапне.</param>
public sealed record AffectedStepsResponse(int Steps);

/// <summary>Створений документ.</summary>
/// <param name="DocumentId">Ідентифікатор.</param>
public sealed record DocumentIdResponse(long DocumentId);

/// <summary>Created role.</summary>
/// <param name="RoleId">Identifier.</param>
public sealed record RoleIdResponse(int RoleId);

/// <summary>
/// Створений користувач.
/// </summary>
/// <remarks>⛔ Neither the password nor its hash is here and must never be (FR-6.11).</remarks>
/// <param name="UserId">Identifier.</param>
public sealed record UserIdResponse(int UserId);

/// <summary>Created dynamic table row.</summary>
/// <param name="RowKey">Row key; formulas and the audit refer to it.</param>
/// <param name="RecalculationJobId">
/// Задача формул нового рядка (колонки <c>SHEETNAME()</c>); <c>null</c> — задачі немає. Клієнт стежить за нею, як за
/// <c>recalculationJobId</c> PATCH.
/// </param>
public sealed record RowKeyResponse(string RowKey, string? RecalculationJobId = null);

/// <summary>Видалений рядок динамічної таблиці (D3).</summary>
/// <param name="RecalculationJobId">Задача перерахунку, поставлена видаленням; <c>null</c> — таблиця без колонок.</param>
public sealed record DeleteRowResponse(string? RecalculationJobId);

/// <summary>
/// Розпочатий сеанс симуляції.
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
/// Прийнятий у чергу перерахунок.
/// </summary>
/// <param name="JobId">Job.</param>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period; a recalculation always addresses a document × period pair.</param>
/// <param name="Skipped">
/// ✎ UAT-recalc-ux: ЗАТВЕРДЖЕНІ аркуші, які перерахунок пропускає (їхні дані й результати не змінюються,
/// ФВ-9.17); подані перераховуються й позначаються. Порожньо — пропусків немає.
/// </param>
/// <param name="SkippedTruncated">Пропущених більше, ніж у <paramref name="Skipped"/> (стеля 200).</param>
/// <param name="NothingToRecalculate">
/// Усе, що просили перерахувати, затверджено: задачу НЕ поставлено (<paramref name="JobId"/> —
/// <c>null</c>, відповідь <c>200</c>), перелік — у <paramref name="Skipped"/>.
/// </param>
public sealed record RecalculationAcceptedResponse(
    string? JobId, long DocumentId, int PeriodKey,
    IReadOnlyList<Ecr.Application.Calculations.SkippedSheet> Skipped,
    bool SkippedTruncated,
    bool NothingToRecalculate);

/// <summary>
/// Прийнятий у чергу перенос проєкту на нову версію шаблону (D-2 RC15B).
/// </summary>
/// <param name="JobId">Job: <c>GET /jobs/{jobId}</c> gives progress and the summary.</param>
/// <param name="DocumentId">Document the transfer was opened from (its whole project is transferred).</param>
public sealed record MigrationAcceptedResponse(string JobId, long DocumentId);

/// <summary>
/// Прийнятий у чергу перерахунок УСЬОГО проєкту (Q-151).
/// </summary>
/// <param name="JobId">Job.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="PeriodKey">Period; <c>null</c> — the full year, all project documents.</param>
/// <param name="Skipped">
/// ✎ UAT-recalc-ux: ЗАТВЕРДЖЕНІ аркуші, які перерахунок пропускає (лише видимі читачеві); порожньо — пропусків
/// немає.
/// </param>
/// <param name="SkippedTruncated">Пропущених більше, ніж у <paramref name="Skipped"/> (стеля 200).</param>
/// <param name="NothingToRecalculate">
/// У названому періоді затверджено все: задачу НЕ поставлено (<paramref name="JobId"/> — <c>null</c>,
/// відповідь <c>200</c>).
/// </param>
public sealed record ProjectRecalculationAcceptedResponse(
    string? JobId, int ProjectId, int? PeriodKey,
    IReadOnlyList<Ecr.Application.Calculations.SkippedSheet> Skipped,
    bool SkippedTruncated,
    bool NothingToRecalculate);
