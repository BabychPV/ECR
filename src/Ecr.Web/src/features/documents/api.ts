import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { versionSortParam, versionsToParam, type VersionSort } from './documentVersion';
import { tableStatusKey } from './tableStatusKey';

/**
 * Fill state of one document table (`BE-10`).
 *
 * ⚠ The type comes from the GENERATED schema, not hand-written. Hand-written
 * response types are exactly what caused `A7-34`/`A7-35`/`A7-36`: a field named differently than on
 * the server breaks nothing — it is simply `undefined`, while the compiler promised
 * a number.
 */
export type TableStatus = components['schemas']['TableStatusDto'];

/**
 * Status of the document tables for a period.
 *
 * ⛔ The address is written IN FULL next to the `apiFetch` call, not assembled
 * from a helper. The guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks in the
 * client code for exactly the `/api/v1/…` literals together with a function nearby; a prefix extracted into a
 * helper would make the action "unreachable from the UI" for the guard.
 */
function tableStatus(documentId: number, periodKey: number): Promise<TableStatus[]> {
  return apiFetch<TableStatus[]>(
    `/api/v1/documents/${String(documentId)}/tables/status?periodKey=${String(periodKey)}`,
  );
}

/**
 * Fill state of the document tables.
 *
 * ⚠ The query key is SEPARATE from `['document-tables', …]`: the document structure
 * is read once on open, while the fill state changes after every
 * cell write. A shared key would mean either re-reading the structure for the
 * counter, or a counter frozen at the moment the page was opened.
 */
export function useTableStatus(
  documentId: number,
  periodKey: number,
): UseQueryResult<TableStatus[]> {
  return useQuery({
    queryKey: tableStatusKey(documentId, periodKey),
    queryFn: () => tableStatus(documentId, periodKey),
  });
}

/** How many tables are completely filled and how many there are in total. */
interface FillSummary {
  /** Tables in which all cells that a person has to fill are filled. */
  filled: number;

  /** Tables where there is something for a person to fill (`inputCells > 0`, `R-13`). */
  total: number;

  /**
   * ✎ 12.11 (U3, live pass W15r: "0 of 49" on a document with data in many tables): tables with at least one
   * entered value. "Completely" requires EVERY input cell, optional ones too, so on live data it is almost
   * always 0 — and without this number the caption read as "nothing entered".
   */
  withData: number;

  /**
   * Whether there is at least one violation of level `Error`.
   *
   * ⛔ `null` — the document was NOT CHECKED for this period, which is not the same as
   * "no violations". A green state under an unchecked document is the same
   * untruth as `A7-28`: people rely on it when submitting reports.
   */
  hasErrors: boolean | null;
}

/**
 * Reduces the table list to "68 of 91".
 *
 * ⛔ `R-13`. A table WITHOUT any input cell (`inputCells === 0` — all
 * formula-based, closed by a period rule, or dynamic with no rows) used to be
 * considered FILLED — "nothing to fill, hence filled". On an empty
 * document this gave "Tables filled completely: 92 of 92": a number
 * relied on when deciding whether to submit the report. Now such a table is in NEITHER
 * the numerator NOR the denominator: only tables where there is something for a person to
 * fill are counted — and the document still reaches 100 % when everything
 * that can be filled is filled.
 */
export function summarize(tables: readonly TableStatus[]): FillSummary {
  const validated = tables.some((table) => table.errorCount !== null);
  const toFill = tables.filter((table) => table.inputCells > 0);

  return {
    filled: toFill.filter((table) => table.filledCells >= table.inputCells).length,
    total: toFill.length,
    withData: toFill.filter((table) => table.filledCells > 0).length,
    hasErrors: validated ? tables.some((table) => (table.errorCount ?? 0) > 0) : null,
  };
}

/**
 * Deletes a draft document (right `Document.Delete`).
 *
 * ⚠ Not a draft (at least one sheet submitted, approved, rejected, or already in
 * approval) — `409` `ECR-DOC-0409`, the reason is in `messageKey`; someone else's — `404`.
 */
export function deleteDocument(documentId: number, confirmLostData = false): Promise<void> {
  // ✎ P-1129-ACCESS (R1): `confirmLostData` — the person saw whose entered data will disappear (owner mode).
  return confirmLostData
    ? apiFetch<void>(`/api/v1/documents/${String(documentId)}?confirmLostData=true`, { method: 'DELETE' })
    : apiFetch<void>(`/api/v1/documents/${String(documentId)}`, { method: 'DELETE' });
}

/** Document list row (`hasLateEdits` — `BE-09b`); type — from the generated schema. */
export type DocumentSummary = components['schemas']['DocumentSummary'];

/** A page of the document list. */
export type DocumentListPage = components['schemas']['PagedResultOfDocumentSummary'];

/**
 * Values of the `state` filter — the `DocumentStatus` names on the server plus ✎ UAT-recalc-ux `PartlySubmitted`
 * (`02-contracts.md`, "Document approval state") and ✎ B147 `NoApproval` (template version for a period without submission and
 * approval); the server rejects anything else with `422`.
 */
export type DocumentStateFilter = 'Draft' | 'PartlySubmitted' | 'Submitted' | 'Approved' | 'Rejected' | 'NoApproval';

/** Document list parameters (`BE-09b`). */
interface DocumentListParams {
  periodKey: number | null;
  /**
   * ✎ Period clarity (item e): the list year when no month is chosen ("All months"): the server returns `periodStates` for
   * 12 months and filters `state` by year. ⚠ It does not go together with `periodKey` — the month takes precedence.
   */
  year?: number | null;
  cursor?: string | null;
  /** ⚠ Only together with `periodKey` or `year` (✎ Period clarity: state by year); without them the server answers `422`. */
  state?: DocumentStateFilter | null;
  /** Only documents where I am the author or submitted a sheet. ⛔ Not together with `ownerUserId` — the server answers `422`. */
  mine?: boolean;
  /** ✎ D-450: only documents of this person (owner = author, `CreatedByUserId`); `null` — anyone's. */
  ownerUserId?: number | null;
  /**
   * Only documents with late edits (`IsLateEdit`, `D-70`).
   *
   * ⚠ Unlike `state`, it works WITHOUT `periodKey` — for any period
   * (`BE-09b`): do not make it depend on the chosen period.
   */
  hasLateEdits?: boolean;
  /**
   * ✎ 10.11 "Reopened months": only documents with an active exception "closed month reopened for the document"
   * (`hasReopenedMonths=true`; for a year, a month, or any). Goes into the request only when `true`.
   */
  hasReopenedMonths?: boolean;
  /**
   * Only documents with stale methodology results (`resultsStale=true`).
   *
   * ⛔ Only together with `periodKey` or (✎ g4) `year` — then stale in at least one period of the year; without both the server
   * answers `422` (`ECR-REQ-0422.resultsStaleNeedsPeriod`).
   */
  resultsStale?: boolean;
  /** Substring of the document key or name (`UI-18`); empty — no search. */
  q?: string;
  /** Only documents of this project. */
  projectId?: number | null;
  /** `'me'` - staleness caused by edits of the current user; ⚠ only together with `resultsStale`. */
  staleBy?: 'me';
  /** "Version" column: only documents of these template versions (per period; `templateVersions=1.0,2.3`); empty — no filter. */
  templateVersions?: readonly string[];
  /** "Version" column: sort by version (`sort=templateVersion` / `sort=-templateVersion`); `null` — by Id. */
  versionSort?: VersionSort | null;
  /**
   * ✎ B109: only documents whose template version in effect in the period / year belongs to the template with this code (`templateCode=HSE400`);
   * unknown code — empty list. Empty — no filter.
   */
  templateCode?: string | null;
  /** Page size; without it — 50 (the server ceiling is 500). */
  limit?: number;
}

/**
 * A page of the document list with filters.
 *
 * ⚠ Empty parameters do NOT go into the request: `state=` without a value is read by the server as
 * "no filter", but `mine=false` in the address is just noise in the link. Likewise
 * `hasLateEdits` goes into the request only when `true`.
 */
export function listDocuments(params: DocumentListParams): Promise<DocumentListPage> {
  const query = new URLSearchParams({ limit: String(params.limit ?? 50) });
  if (params.periodKey !== null) query.set('periodKey', String(params.periodKey));
  else if (params.year) query.set('year', String(params.year));
  if (params.cursor) query.set('cursor', params.cursor);
  if (params.state) query.set('state', params.state);
  // ✎ D-450: "mine" and a specific person are mutually exclusive (server: `422 ownerWithMine`); the person takes precedence.
  if (params.ownerUserId) query.set('ownerUserId', String(params.ownerUserId));
  else if (params.mine) query.set('mine', 'true');
  if (params.hasLateEdits) query.set('hasLateEdits', 'true');
  if (params.hasReopenedMonths) query.set('hasReopenedMonths', 'true');
  if (params.resultsStale) query.set('resultsStale', 'true');
  if (params.q) query.set('q', params.q);
  if (params.projectId) query.set('projectId', String(params.projectId));
  if (params.staleBy) query.set('staleBy', params.staleBy);
  const templateVersions = versionsToParam(params.templateVersions ?? []);
  if (templateVersions !== null) query.set('templateVersions', templateVersions);
  const sort = versionSortParam(params.versionSort ?? null);
  if (sort !== null) query.set('sort', sort);
  if (params.templateCode) query.set('templateCode', params.templateCode);

  return apiFetch<DocumentListPage>(`/api/v1/documents?${query.toString()}`);
}

/** ✎ D-450: owner of documents in the "Owner" filter choice; type — from the generated schema. */
export type DocumentOwnerOption = components['schemas']['DocumentOwnerOption'];

/**
 * ✎ D-450: owners of documents I can see (the same visibility boundary as the list) — up to 50 people; the rest is found by
 * `q` (name substring).
 *
 * ⚠ The address goes through `URLSearchParams` in a template with a single literal, as in `listDocuments`: the consumer guard takes the whole
 * content between the quotes.
 */
export function listDocumentOwners(params: {
  readonly projectId: number | null;
  readonly periodKey: number | null;
  readonly q: string;
}): Promise<readonly DocumentOwnerOption[]> {
  const query = new URLSearchParams();
  if (params.projectId !== null) query.set('projectId', String(params.projectId));
  if (params.periodKey !== null) query.set('periodKey', String(params.periodKey));
  if (params.q !== '') query.set('q', params.q);

  return apiFetch<components['schemas']['DocumentOwnersResponse']>(`/api/v1/documents/owners?${query.toString()}`).then(
    (response) => response.items,
  );
}

/** Options of the "Version" filter: all versions of visible documents in natural order and the number of documents without a version. */
export interface DocumentTemplateVersionOptions {
  readonly versions: readonly string[];
  readonly withoutVersionCount: number;
}

/**
 * All template versions among documents I can see (the same visibility boundary as the list) — options of the "Version" filter.
 * The version is by `periodKey` (without it — the project's current version), as in the column.
 *
 * ⚠ The address goes through `URLSearchParams` in a template with a single literal, as in `listDocumentOwners`.
 */
export function listDocumentTemplateVersions(params: {
  readonly projectId: number | null;
  readonly periodKey: number | null;
}): Promise<DocumentTemplateVersionOptions> {
  const query = new URLSearchParams();
  if (params.projectId !== null) query.set('projectId', String(params.projectId));
  if (params.periodKey !== null) query.set('periodKey', String(params.periodKey));

  return apiFetch<components['schemas']['DocumentTemplateVersionsResponse']>(
    `/api/v1/documents/template-versions?${query.toString()}`,
  ).then((response) => {
    // Response not per contract (no string versions) - this is a failure: the page stays on the versions of the loaded list.
    if (!Array.isArray(response.items) || response.items.some((item) => typeof item.version !== 'string')) {
      throw new Error('template-versions: unexpected response');
    }

    return { versions: response.items.map((item) => item.version), withoutVersionCount: response.withoutVersionCount };
  });
}

/*
 * ✎ Budget D-132: the list summary (`useDocumentListSummary`) lives in `./listSummary`: it is used by the shell menu badge,
 * and a static import of THIS file put the whole documents API into the entry chunk of every route. Re-export — for existing
 * imports.
 */
export { useDocumentListSummary, type DocumentListSummaryPolicy } from './listSummary';

/** The right under which the server accepts a change of the document business key (ФВ-3.9). */
export const ChangeDocumentKeyPermission = 'Document.ChangeKey';

/**
 * The longest document business key — a mirror of
 * `ChangeDocumentKeyHandler.MaxKeyLength` (column `doc.Document.BusinessKey`).
 */
export const BusinessKeyMaxLength = 200;

/** Parameters of the document business key change. */
interface ChangeDocumentKeyParams {
  readonly documentId: number;
  /** New key. */
  readonly businessKey: string;
  /** The key the person SEES on screen right now; a mismatch with the current one — `409 rekeyStale`. */
  readonly expectedBusinessKey: string;
  /** Reason; required, goes into the audit. */
  readonly reason: string;
}

/**
 * Changes the document business key (ФВ-3.9): right `Document.ChangeKey` + a Write
 * grant on the project.
 *
 * ⚠ Key taken — `409` `err.ECR-DOC-0409.rekeyDuplicate`; submitted or
 * approved sheet — `409` `err.ECR-DOC-0409.rekeyLocked`; `expectedBusinessKey`
 * differs from the current one (someone already changed the key) — `409` `err.ECR-DOC-0409.rekeyStale`;
 * empty reason, or key outside 1–200 characters, or equal to the current one — `422`
 * `err.ECR-DOC-0422.rekeyReasonRequired`/`rekeyKeyInvalid`.
 */
export function changeDocumentBusinessKey(params: ChangeDocumentKeyParams): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(params.documentId)}/business-key`, {
    method: 'POST',
    body: JSON.stringify({
      businessKey: params.businessKey,
      expectedBusinessKey: params.expectedBusinessKey,
      reason: params.reason,
    } satisfies components['schemas']['ChangeDocumentKeyRequest']),
  });
}
