import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { versionSortParam, versionsToParam, type VersionSort } from './documentVersion';

// Apart from `api.ts`: the open document page and its grid need only the table states from there (bundle budget).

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
