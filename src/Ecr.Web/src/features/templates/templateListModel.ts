import type { TemplateSummary, TemplateVersionSummary } from '@/api/types';
import { localized, type LocalizedText } from '@/shared/i18n/localized';

/** The template version state (`schema.d.ts` → `TemplateVersionStatus`). */
type TemplateVersionStatus = TemplateVersionSummary['status'];

/**
 * A list template with the fields added by the "Analysis" contract
 * (`lane/analiz/ui-template-summary-ext`).
 *
 * ⚠ The fields are OPTIONAL deliberately: the branch must build and work both before and
 * after that contract. Without the field (old server) the column/metric is not
 * drawn (`D15-06`), rather than showing "0". When the contract is in `schema.d.ts`,
 * the intersection simply coincides with `TemplateSummary`.
 */
export type TemplateListSummary = TemplateSummary & {
  readonly nameL10n?: LocalizedText | null;
  readonly isArchived?: boolean;
  readonly documentCount?: number;
  readonly updatedAt?: string | null;
  readonly draftAuthorDisplayName?: string | null;
  readonly draftCreatedAt?: string | null;
};

/** The template state in the list: the version state or the archive of the template itself. */
export type TemplateListState = TemplateVersionStatus | 'Archived';

/**
 * A template list row (`UI-34`, mockup `screens-templates.js` → "1.
 * /admin/templates — list"): the current published version, the draft and the
 * template state — from `TemplateSummary` (name, archive, documents, date, draft
 * author) and the version bundle.
 *
 * ⛔ What the server does not return (the moment of the last draft edit, the
 * archiving date) is deliberately ABSENT here (`D15-06`): an invented cell would lie.
 */
export interface TemplateListRow {
  readonly template: TemplateListSummary;

  /** The name in the interface language; empty — the server gave no name. */
  readonly name: string;

  /** Template versions in the server response order (by ascending Id). */
  readonly versions: readonly TemplateVersionSummary[];

  /** The latest published version — new documents are created from it. */
  readonly current: TemplateVersionSummary | null;

  /** The open draft — the latest version in the `Draft` state. */
  readonly draft: TemplateVersionSummary | null;

  /**
   * The latest deprecated version — shown only when there is no current one:
   * "1.0.0 — no current version" says more than an empty cell.
   */
  readonly lastDeprecated: TemplateVersionSummary | null;

  /**
   * The template state for the column and the "State" filter.
   *
   * ⚠ The template archive (`isArchived`) beats the versions: an archived template is not
   * offered for new documents, whichever version is published.
   * Otherwise — derived from the versions: a published exists → `Published`; otherwise a
   * draft exists → `Draft`; otherwise only deprecated → `Deprecated`; no versions →
   * `null`.
   */
  readonly state: TemplateListState | null;
}

function lastOf(
  versions: readonly TemplateVersionSummary[],
  status: TemplateVersionStatus,
): TemplateVersionSummary | null {
  for (let index = versions.length - 1; index >= 0; index -= 1) {
    const version = versions[index];
    if (version?.status === status) return version;
  }

  return null;
}

/** Builds a list row from a template and its versions. */
export function toTemplateListRow(
  template: TemplateListSummary,
  versions: readonly TemplateVersionSummary[],
): TemplateListRow {
  const current = lastOf(versions, 'Published');
  const draft = lastOf(versions, 'Draft');
  const lastDeprecated = current === null ? lastOf(versions, 'Deprecated') : null;

  const state: TemplateListState | null = template.isArchived === true
    ? 'Archived'
    : current !== null
      ? 'Published'
      : draft !== null
        ? 'Draft'
        : lastDeprecated !== null
          ? 'Deprecated'
          : null;

  return { template, name: localized(template.nameL10n), versions, current, draft, lastDeprecated, state };
}

/** Whether the row passes the chosen strip metric. */
export function matchesStat(row: TemplateListRow, stat: string | null): boolean {
  if (stat === 'published') return row.current !== null;
  if (stat === 'drafts') return row.draft !== null;
  if (stat === 'documents') return (row.template.documentCount ?? 0) > 0;

  return true;
}

/**
 * The value of the "published" tile: how many templates pass the filter of the same tile (`matchesStat`).
 *
 * ⚠ N4-03: earlier the tile counted VERSIONS, while a click on it showed TEMPLATES — the number and the list diverged.
 * Now one predicate for both.
 */
export function publishedCount(rows: readonly TemplateListRow[]): number {
  return rows.filter((row) => matchesStat(row, 'published')).length;
}

/**
 * How many documents rely on the templates (mockup: "documents using them").
 *
 * ⚠ The server counts only documents of projects visible to this reader: the sum is "your
 * documents", not all in the system.
 */
export function documentCount(rows: readonly TemplateListRow[]): number | null {
  // ⚠ `null` — the server does not return the counter (before the contract): no metric.
  if (!rows.some((row) => row.template.documentCount !== undefined)) return null;

  return rows.reduce((sum, row) => sum + (row.template.documentCount ?? 0), 0);
}

/** How many templates have an open draft (mockup: "drafts in progress"). */
export function draftCount(rows: readonly TemplateListRow[]): number {
  return rows.filter((row) => matchesStat(row, 'drafts')).length;
}

/**
 * The list filter: search by code (case-insensitive), state and the strip metric.
 *
 * ⚠ The search is by the code and the name in the interface language: exactly what is visible in
 * the row. Searching by what is not on screen (a name in another language) would mean
 * finding rows "for no reason".
 */
export function filterTemplateRows(
  rows: readonly TemplateListRow[],
  filter: { readonly query: string | null; readonly state: string | null; readonly stat: string | null },
): readonly TemplateListRow[] {
  const needle = (filter.query ?? '').trim().toLowerCase();

  return rows.filter(
    (row) =>
      (needle.length === 0 ||
        row.template.code.toLowerCase().includes(needle) ||
        row.name.toLowerCase().includes(needle)) &&
      (filter.state === null || row.state === filter.state) &&
      matchesStat(row, filter.stat),
  );
}
