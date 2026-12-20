import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import type { CellChangePage } from '@/api/types';
import { todayDateOnly } from '@/shared/format';
import { fileNameOf } from '@/shared/download/fileName';

/*
 * ⛔ The address is written IN FULL and next to the `apiFetch` call, not assembled
 * from a helper. The guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` searches the
 * client code for exactly the `/api/v1/…` literals together with the function next to them; a prefix extracted
 * into a helper would make the action «unreachable from the interface» for the guard.
 */

/**
 * Change origin — the same values that `aud.CellChange.Origin` writes.
 * ✎ D-442: `ApproverEdit` — an edit by the approver of the current step on a submitted sheet before approval.
 * ✎ D-461: `FormulaOverride` — a manual value instead of a formula (with a reason); `FormulaRestored` — the manual value
 * was removed, the cell is calculated by the formula again (server `CellChangeOrigins.FormulaOverride`/`FormulaRestored`).
 */
export const cellChangeOrigins = [
  'UserEdit',
  'ApproverEdit',
  'Import',
  'ImportOverwrite',
  'FormulaOverride',
  'FormulaRestored',
  // ✎ D-603: a manual value instead of PI (a person) and a return to the PI value (the system — the number in the cell is from PI).
  'SourceOverride',
  'SourceRestored',
  'Recalculation',
  // ✎ C-1 (D-475): the calculation error event and its resolution — they do not change the value (system, not human).
  'CalcError',
  'CalcErrorResolved',
  'Migration',
] as const;

/**
 * Origins behind which stands a PERSON: an edit in the grid and an Excel workbook import (both the ordinary one and the one with
 * an explicit overwrite). The same as the server `CellChangeOrigins.IsHuman` / `HumanOriginsSql`.
 *
 * ⛔ AN-115: recalculation, integration, migration — the system. They also carry `changedByUserId` (whoever
 * launched them), but a name next to a number computed by a formula would read as «he entered this».
 * An import is the opposite: the number from the workbook was entered and applied by a specific person, and «system» would hide them.
 */
export const humanCellChangeOrigins: readonly string[] = [
  'UserEdit',
  'ApproverEdit',
  'Import',
  'ImportOverwrite',
  // ✎ D-461: as on the server (`IsHuman`), both are human: a manual value is set and removed by a person with the right.
  'FormulaOverride',
  'FormulaRestored',
  // ✎ D-603: a manual value instead of PI — a person; `SourceRestored` deliberately NOT (as `CellChangeOrigins.IsHuman`).
  'SourceOverride',
];

/** Whether a person made a change with this origin (`humanCellChangeOrigins`). */
export function isHumanOrigin(origin: string | null | undefined): boolean {
  return origin !== null && origin !== undefined && humanCellChangeOrigins.includes(origin);
}

/**
 * ✎ D-461: the reason with which a template version transfer returns the formula instead of the manual value
 * (`FormulaOverrideMigration.Reason` on the server — an immutable constant, like «Excel import»).
 */
export const VersionMigrationReason = 'Version migration';

/**
 * Whether a CELL change was made by a person — by origin and, for a formula return, by reason.
 *
 * ✎ D-461 (human's decision 30.10): `FormulaRestored` recorded by a VERSION TRANSFER (`reason = "Version migration"`) is
 * a system action: the author is shown as «System», and whoever launched the transfer is visible in the tooltip (the journal row
 * keeps their `changedByUserId` — nothing is rewritten). The server considers this origin human
 * (`CellChangeOrigins.IsHuman`): the rules «do not overwrite manual» and `HumanOriginsSql` rely on it, so
 * the distinction lives here only for DISPLAY, not as a change of the origin class in the journal.
 */
export function isHumanCellChange(change: { readonly origin: string | null | undefined; readonly reason?: string | null | undefined }): boolean {
  if (change.origin === 'FormulaRestored' && change.reason === VersionMigrationReason) return false;

  return isHumanOrigin(change.origin);
}

/**
 * How many months changes stay in the «hot» journal (`aud.CellChange`); older partitions are moved by the nightly job
 * to the audit archive (`arc.AuditCellChange`, `arc.usp_ArchiveAudit`).
 *
 * ⚠ The same number as `PartitionCheckJob.AuditArchiveOlderThanMonths` on the server (D-247, assumption
 * 24 months). Here it is only for the «Archive» hint — reading the archive does NOT depend on it: the server returns
 * both hot and archived data for any window, and the archive row itself carries `fromArchive`.
 */
export const AuditHotMonths = 24;

/** Width of the «Archive» window — less than the server ceiling of 92 days: a daily zone shift will not exceed it. */
export const ArchiveWindowDays = 90;

/**
 * The window «last 90 days before the archive boundary» (NFR-8.9.6): `to` — the day before the first of the month
 * `AuditHotMonths` months ago; both dates are inclusive, in the browser zone, like the other journal windows.
 */
export function archiveWindow(today: Date = new Date()): { readonly from: string; readonly to: string } {
  const boundary = new Date(today.getFullYear(), today.getMonth() - AuditHotMonths, 1);
  const to = new Date(boundary.getFullYear(), boundary.getMonth(), boundary.getDate() - 1);
  const from = new Date(to.getFullYear(), to.getMonth(), to.getDate() - (ArchiveWindowDays - 1));

  return { from: todayDateOnly(from), to: todayDateOnly(to) };
}

/** A calendar date without the hour — exactly what `<input type="date">` returns. */
const DateOnly = /^(\d{4})-(\d{2})-(\d{2})$/;

/**
 * WINDOW BOUNDARY CONTRACT. ONE option was chosen and is recorded here.
 *
 * ⛔ **`From` and `To` are calendar dates, both INCLUSIVE.** The day named in `To`
 * belongs to the window entirely. That is how a person reads the «From / To» labels, and that is
 * why the caption does not change.
 *
 * ⛔ **The server stays unchanged, and this is not a compromise.** On the server `from`/`to` are
 * not dates but UTC INSTANTS (`ChangedAt >= @from AND ChangedAt < @to`,
 * `AuditReader`), and `to` is exclusive. Adding a day there (`to.AddDays(1)`) would
 * break everyone who passes a true instant: the single-cell history page,
 * CSV export, end-to-end tests — they all send `…T17:20:00Z`, and
 * «plus a day» would shift their window a day forward. Besides, the server does not know the
 * zone of the viewer, so «end of day» on the server has no meaning.
 * The day was being lost EXACTLY HERE — where a calendar date becomes an instant, and this
 * place is one, and it is on the client.
 *
 * ⚠ **The zone is the browser's, deliberately.** `ChangedAt` is stored in UTC, and on screen
 * it is printed by `Timestamp` → `Intl.DateTimeFormat` WITHOUT `timeZone`, i.e. in
 * the browser zone. The window boundary must live in the same zone in which the person
 * reads the rows — otherwise the screen would hide a row whose printed time lies
 * inside the entered dates, and that would be the same defect, just by an hour.
 *
 * ⚠ **Why NOT the site zone, as in `PeriodsPage`/`ArchiveJob`.** `Site time
 * zone` is a property of the PROJECT (`Project.TimeZoneId`); periods and archiving
 * live inside one project, so for them this value is defined. The audit
 * journal is cross-cutting: a request without `documentId` goes across all projects, and a single
 * site zone does not exist for it. A third way was not invented — the same
 * principle was taken («the boundary in the same zone as the displayed value»), and here it
 * yields the browser zone.
 *
 * ⚠ A value that is NOT a bare date (a ready ISO instant) passes through as is:
 * it has already been brought to an instant, and a second shift would corrupt it.
 */
function instant(value: string, plusDays: number): string {
  const parts = DateOnly.exec(value);

  if (parts === null) return value;

  // ⚠ `new Date(year, month, day + 1)` itself rolls over the end of month and
  // year, and it is the one that gives MIDNIGHT IN THE BROWSER ZONE. `new Date('2026-09-23')`
  // would give UTC midnight — exactly the silent one-day error this code fixes.
  const at = new Date(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3]) + plusDays);

  return Number.isNaN(at.getTime()) ? value : at.toISOString();
}

/** Window start: midnight of the named date in the browser zone. */
function windowStart(value: string): string {
  return instant(value, 0);
}

/**
 * Window end: midnight of the NEXT day in the browser zone.
 *
 * ⛔ The plus one day is the fix. The server compares `ChangedAt < @to`, so
 * «`to` = midnight of the named day» excluded the whole named day. The consequence was
 * silent and the worst possible: the default window ends TODAY,
 * people also look at the journal today («who just changed this») — and it answered
 * «no changes», i.e. untruth.
 */
function windowEnd(value: string): string {
  return instant(value, 1);
}

/**
 * The order of audit journal pages — SERVER-side ONLY (client-side sorting of one page would be wrong across
 * pages). The default is newest first; the cursor is tied to the order, so changing the order resets the cursor.
 */
export type AuditSort = components['schemas']['AuditSort'];

/** Default order: the server returns it when `sort` is not set, so it does not get into the address. */
export const DefaultAuditSort: AuditSort = 'ChangedAtDesc';

/** Adds `sort` to the request if the order is not the default (the address stays readable). */
function applySort(params: URLSearchParams, sort: AuditSort | null | undefined): void {
  if (sort !== null && sort !== undefined && sort !== DefaultAuditSort) params.set('sort', sort);
}

/** Cell change journal filter. */
interface CellChangeFilter {
  /** Page order; `undefined` — the default (newest first). */
  readonly sort?: AuditSort | null;
  /** Window start (`YYYY-MM-DD` or ISO); **required**. The date is INCLUSIVE. */
  readonly from: string;
  /** Window end; **required**. The date is INCLUSIVE: the named day is in the window (see `windowEnd`). */
  readonly to: string;
  readonly documentId?: number | null;
  readonly rowKey?: string | null;
  readonly columnDefId?: number | null;
  /** Change author — `UserId`, not SID. */
  readonly author?: number | null;
  /** ✎ fx-admin-polish-2: author by key (`key` from `GET /audit/authors`, `system`, `anonymous`) — this is how it goes in the screen address. */
  readonly authorKey?: string | null;
  readonly origin?: string | null;
  readonly lateOnly?: boolean;
  /** Reporting period of changes (AN-98): filtered on the server before the page; `null` — all periods. */
  readonly periodKey?: number | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/**
 * The filter addresses EXACTLY ONE cell — document, row and column together.
 *
 * ⚠ This is not cosmetics: for such a request the server requires `Document.View` instead of
 * `Security.ViewAudit` and allows a 13-month window instead of 92 days (`D15-16`).
 * The client must know the difference so as not to show «window too large» where
 * the server would accept it.
 */
export function isSingleCell(filter: CellChangeFilter): boolean {
  return (
    filter.documentId !== null &&
    filter.documentId !== undefined &&
    filter.rowKey !== null &&
    filter.rowKey !== undefined &&
    filter.rowKey.length > 0 &&
    filter.columnDefId !== null &&
    filter.columnDefId !== undefined
  );
}

/**
 * Journal request string.
 *
 * ⛔ Via `URLSearchParams`, not by concatenation: `rowKey` is arbitrary text from the
 * template, and `&`, `#` or a space in it would otherwise break the address. It was
 * on an unencoded `#` that `smoke.ps1` already failed (step 17, CLAUDE.md).
 *
 * ⚠ Empty values do NOT get into the request at all. The server treats `?rowKey=`
 * as an absent filter, but an address with empty tails accumulates them and becomes
 * unreadable — and it is the address a person sends to a colleague.
 */
export function cellChangesQuery(filter: CellChangeFilter): string {
  const params = new URLSearchParams();

  params.set('from', windowStart(filter.from));
  params.set('to', windowEnd(filter.to));
  params.set('limit', String(filter.limit ?? 100));

  if (filter.documentId !== null && filter.documentId !== undefined) {
    params.set('documentId', String(filter.documentId));
  }

  if (filter.rowKey !== null && filter.rowKey !== undefined && filter.rowKey.length > 0) {
    params.set('rowKey', filter.rowKey);
  }

  if (filter.columnDefId !== null && filter.columnDefId !== undefined) {
    params.set('columnDefId', String(filter.columnDefId));
  }

  if (filter.author !== null && filter.author !== undefined) {
    params.set('author', String(filter.author));
  }

  if (filter.authorKey !== null && filter.authorKey !== undefined && filter.authorKey.length > 0) {
    params.set('authorKey', filter.authorKey);
  }

  if (filter.origin !== null && filter.origin !== undefined && filter.origin.length > 0) {
    params.set('origin', filter.origin);
  }

  // ⚠ `lateOnly=false` is not sent: the boolean defaults to `false` anyway,
  // and the parameter in the address would look like a deliberately chosen filter.
  if (filter.lateOnly === true) {
    params.set('lateOnly', 'true');
  }

  if (filter.periodKey !== null && filter.periodKey !== undefined) {
    params.set('periodKey', String(filter.periodKey));
  }

  applySort(params, filter.sort);

  if (filter.cursor !== null && filter.cursor !== undefined && filter.cursor.length > 0) {
    params.set('cursor', filter.cursor);
  }

  return params.toString();
}

/**
 * ✎ AC-8: request string of `GET /audit/cells/columns` — document columns changed in the window («Column» filter options).
 * The window — the same day boundaries in the browser zone as in the list (`windowStart`/`windowEnd`).
 */
export function cellChangeColumnsQuery(from: string, to: string, documentId: number): string {
  const params = new URLSearchParams();
  params.set('from', windowStart(from));
  params.set('to', windowEnd(to));
  params.set('documentId', String(documentId));
  return params.toString();
}

/**
 * Request string of the cell journal CSV export: the same filters and order as in the list, WITHOUT `limit` and `cursor` —
 * the export returns the whole filter result (up to the server ceiling), not a page.
 */
function cellsExportQuery(filter: CellChangeFilter): string {
  const params = new URLSearchParams(cellChangesQuery({ ...filter, cursor: null }));
  params.delete('limit');

  return params.toString();
}

/** A page of the structure changes journal (`BE-16`). */
export type StructureChangePage = components['schemas']['PagedResultOfStructureChangeView'];

/** Structure changes journal filter; the window is **required**, as in the cell journal. */
interface StructureChangeFilter {
  /** Window start; the date is INCLUSIVE. */
  readonly from: string;
  /** Window end; the date is INCLUSIVE, as in `CellChangeFilter`. */
  readonly to: string;
  readonly entityType?: string | null;
  /** Change author — `UserId`, not SID. */
  readonly changedByUserId?: number | null;
  readonly sort?: AuditSort | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/** Structure changes journal request string — the same rules as in `cellChangesQuery`. */
export function structureChangesQuery(filter: StructureChangeFilter): string {
  const params = new URLSearchParams();

  // ⛔ The same boundary as in `cellChangesQuery`, and the same helper. Two
  // tabs of one screen share ONE date pair; fixing only one would mean
  // that one tab tells the truth and the one next to it does not.
  params.set('from', windowStart(filter.from));
  params.set('to', windowEnd(filter.to));
  params.set('limit', String(filter.limit ?? 100));

  if (filter.entityType !== null && filter.entityType !== undefined && filter.entityType.length > 0) {
    params.set('entityType', filter.entityType);
  }

  if (filter.changedByUserId !== null && filter.changedByUserId !== undefined) {
    params.set('changedByUserId', String(filter.changedByUserId));
  }

  applySort(params, filter.sort);

  if (filter.cursor !== null && filter.cursor !== undefined && filter.cursor.length > 0) {
    params.set('cursor', filter.cursor);
  }

  return params.toString();
}

/**
 * CSV export request string: the same filters as in the list, but WITHOUT `limit` and
 * `cursor` — the export returns the whole filter result, not a page.
 */
function structureExportQuery(filter: StructureChangeFilter): string {
  const params = new URLSearchParams(structureChangesQuery({ ...filter, cursor: null }));
  params.delete('limit');

  return params.toString();
}

/** Downloaded CSV: the body and the name suggested by the server (or `null`). */
interface StructureExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * Structure changes journal CSV (`BE-16`).
 *
 * ⛔ `fetch` → blob, not a link: via a link the browser would show a refusal
 * (`422`, `403`) as raw JSON on an empty page. Here it becomes `EcrApiError`
 * and is shown by `ErrorAlert` with the server's text.
 *
 * ⚠ `method: 'GET'` is named explicitly: the guard `EndpointCoverageTests` derives
 * the method from the function name, and `apiFetchResponse` is not in its list.
 */
export async function fetchStructureExport(filter: StructureChangeFilter): Promise<StructureExportFile> {
  const query = structureExportQuery(filter);
  const response = await apiFetchResponse(`/api/v1/audit/structure/export.csv?${query}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** Cell change journal CSV (hot + archive); the same `fetch` → blob and refusal handling as in `fetchStructureExport`. */
export async function fetchCellsExport(filter: CellChangeFilter): Promise<StructureExportFile> {
  const query = cellsExportQuery(filter);
  const response = await apiFetchResponse(`/api/v1/audit/cells/export.csv?${query}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** Security events journal CSV. */
export async function fetchSecurityExport(filter: SecurityEventFilter): Promise<StructureExportFile> {
  const params = new URLSearchParams(securityEventsQuery({ ...filter, cursor: null }));
  params.delete('limit');
  const response = await apiFetchResponse(`/api/v1/audit/security/export.csv?${params.toString()}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** A page of the approval events journal (`wf.ApprovalEvent`): submission, approval, rejection, return. */
export type WorkflowEventPage = components['schemas']['PagedResultOfWorkflowEventView'];

/** Approval events journal filter; the window is **required**. */
interface WorkflowEventFilter {
  readonly from: string;
  readonly to: string;
  /** `Submit` | `Approve` | `ApproveStep` | `Reject` | `Reopen` | `Recall`. */
  readonly action?: string | null;
  /** Action author — `UserId`. */
  readonly changedByUserId?: number | null;
  readonly documentId?: number | null;
  readonly sort?: AuditSort | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/** Approval events journal request string: window/cursor/order — as in the other journals. */
export function workflowEventsQuery(filter: WorkflowEventFilter): string {
  const params = new URLSearchParams();
  params.set('from', windowStart(filter.from));
  params.set('to', windowEnd(filter.to));
  params.set('limit', String(filter.limit ?? 100));

  if (filter.action !== null && filter.action !== undefined && filter.action.length > 0) {
    params.set('action', filter.action);
  }

  if (filter.changedByUserId !== null && filter.changedByUserId !== undefined) {
    params.set('changedByUserId', String(filter.changedByUserId));
  }

  if (filter.documentId !== null && filter.documentId !== undefined) {
    params.set('documentId', String(filter.documentId));
  }

  applySort(params, filter.sort);

  if (filter.cursor !== null && filter.cursor !== undefined && filter.cursor.length > 0) {
    params.set('cursor', filter.cursor);
  }

  return params.toString();
}

/** Approval events journal CSV. */
export async function fetchWorkflowExport(filter: WorkflowEventFilter): Promise<StructureExportFile> {
  const params = new URLSearchParams(workflowEventsQuery({ ...filter, cursor: null }));
  params.delete('limit');
  const response = await apiFetchResponse(`/api/v1/audit/workflow/export.csv?${params.toString()}`, {
    method: 'GET',
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** A page of the security events journal (`aud.SecurityEvent`, FR-5.24). */
export type SecurityEventPage = components['schemas']['PagedResultOfSecurityEventView'];

/** Security events journal filter; the window is **required**, as in the other journals. */
interface SecurityEventFilter {
  readonly from: string;
  readonly to: string;
  readonly sort?: AuditSort | null;
  /** Event type (`AccessDenied`, …). */
  readonly eventType?: string | null;
  /** Who caused the event — `UserId`, not SID. */
  readonly changedByUserId?: number | null;
  readonly limit?: number;
  readonly cursor?: string | null;
}

/** Security events journal request string: window and cursor — as in the structure journal, event type instead of `entityType`. */
export function securityEventsQuery(filter: SecurityEventFilter): string {
  const params = new URLSearchParams(
    structureChangesQuery({
      from: filter.from,
      to: filter.to,
      changedByUserId: filter.changedByUserId ?? null,
      sort: filter.sort ?? null,
      limit: filter.limit ?? 100,
      cursor: filter.cursor ?? null,
    }),
  );

  if (filter.eventType !== null && filter.eventType !== undefined && filter.eventType.length > 0) {
    params.set('eventType', filter.eventType);
  }

  return params.toString();
}

/** Request string for security event types by window — the same window boundary as in the list (`windowStart`/`windowEnd`). */
export function securityEventTypesQuery(from: string, to: string): string {
  const params = new URLSearchParams();
  params.set('from', windowStart(from));
  params.set('to', windowEnd(to));

  return params.toString();
}

/**
 * ✎ P-1124-4: security event types present in the window — the «Event type» filter options. The field was free text with an
 * EXACT code match on the server (`EventType = @eventType`): typed «Access denied» or «access» gave an empty
 * journal, and a person does not know the code `AccessDenied`.
 */
export function useSecurityEventTypes(from: string, to: string): UseQueryResult<string[]> {
  const query = securityEventTypesQuery(from, to);

  return useQuery({
    queryKey: ['audit-security-event-types', query],
    queryFn: () => apiFetch<string[]>(`/api/v1/audit/security/event-types?${query}`),
    staleTime: 60 * 1000,
  });
}

/** ✎ P-1124-4: structure journal entity types in the window — the «Entity type» filter options (same as above). */
export function useStructureEntityTypes(from: string, to: string): UseQueryResult<string[]> {
  const query = securityEventTypesQuery(from, to);

  return useQuery({
    queryKey: ['audit-structure-entity-types', query],
    queryFn: () => apiFetch<string[]>(`/api/v1/audit/structure/entity-types?${query}`),
    staleTime: 60 * 1000,
  });
}

// ✎ W-3: security, structure and approval journals are read in pages — `journalPages.ts`.

/**
 * A page of the cell change journal.
 *
 * ⛔ The `from`/`to` window is required, and the hook cannot omit it:
 * `aud.CellChange` is partitioned by `ChangedAt`, and a request without bounds would go over
 * ALL partitions, including archived ones. This is not an optimization — it is the difference between
 * «slow» and «server busy».
 *
 * ⚠ The same hook also serves the History tab of the cell inspector: the history
 * of one cell is the filter `documentId + rowKey + columnDefId`, not a separate
 * route (see `isSingleCell`).
 */
export function useCellChanges(
  filter: CellChangeFilter,
  enabled = true,
): UseQueryResult<CellChangePage> {
  const query = cellChangesQuery(filter);

  return useQuery({
    enabled,
    queryKey: ['audit-cells', query],
    queryFn: () => apiFetch<CellChangePage>(`/api/v1/audit/cells?${query}`),
  });
}
