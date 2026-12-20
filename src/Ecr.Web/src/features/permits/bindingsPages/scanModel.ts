import type { TemplateSummary, TemplateVersionSummary } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import type { PermitBinding, PermitBindings } from '../api/bindingsTypes';
import { PermitsPaths } from '../shell/permitPaths';

/**
 * Model of the list of sheet-to-permit bindings (`/admin/permits/bindings`).
 *
 * ⚠ The server has no «all bindings» list: a binding belongs to a template VERSION
 * (`GET /api/v1/template-versions/{id}/permit-bindings`). So the list is assembled on the client: templates are taken,
 * for each — the latest published version and the open draft, and the bindings of each are read by a separate request
 * (with limited parallelism, in batches). Everything here is pure logic without network and React.
 */

/** How many templates are checked per batch («Check more» adds as many again). */
export const ScanPageSize = 20;

/** How many versions are read at once. */
export const ScanConcurrency = 4;

/** Which template version we read: the one documents are created by or the one being edited now. */
export type ScanVersionKind = 'Published' | 'Draft';

/** Template version whose bindings must be read. */
export interface ScanSource {
  /** Stable key: the version. */
  readonly key: string;
  readonly templateId: number;
  readonly templateCode: string;
  /** Name in the interface language; empty — the server gave no name. */
  readonly templateName: string;
  readonly versionId: number;
  readonly version: string;
  readonly kind: ScanVersionKind;
}

/** Scan plan: what to read now and how many templates are covered. */
export interface ScanPlan {
  readonly sources: readonly ScanSource[];
  /** Total templates in the server response. */
  readonly templatesTotal: number;
  /** How many templates went into this batch (the first `limit` by code). */
  readonly templatesChecked: number;
  /** How many of them have neither a published version nor a draft (nothing to read). */
  readonly templatesWithoutVersion: number;
}

function lastWithStatus(
  versions: readonly TemplateVersionSummary[],
  status: ScanVersionKind,
): TemplateVersionSummary | null {
  for (let index = versions.length - 1; index >= 0; index -= 1) {
    const version = versions[index];
    if (version?.status === status) return version;
  }

  return null;
}

/**
 * Builds the plan: the first `limit` templates by code; for each — the latest published version and the latest draft.
 *
 * ⚠ Deprecated (`Deprecated`) versions are not read: documents are no longer created by them, and the list must
 * answer «what is in force and what is in progress». A template without both versions is only counted in `templatesWithoutVersion`.
 */
export function buildScanPlan(
  templates: readonly TemplateSummary[],
  versionsByTemplate: ReadonlyMap<number, readonly TemplateVersionSummary[]>,
  limit: number,
): ScanPlan {
  const ordered = [...templates].sort((a, b) => a.code.localeCompare(b.code));
  const chosen = ordered.slice(0, Math.max(0, limit));
  const sources: ScanSource[] = [];
  let withoutVersion = 0;

  for (const template of chosen) {
    const versions = versionsByTemplate.get(template.id) ?? [];
    const found = [lastWithStatus(versions, 'Published'), lastWithStatus(versions, 'Draft')];
    const kinds: readonly ScanVersionKind[] = ['Published', 'Draft'];
    let any = false;

    found.forEach((version, index) => {
      const kind = kinds[index];
      if (version === null || kind === undefined) return;

      any = true;
      sources.push({
        key: String(version.id),
        templateId: template.id,
        templateCode: template.code,
        templateName: localized(template.nameL10n),
        versionId: version.id,
        version: version.version,
        kind,
      });
    });

    if (!any) withoutVersion += 1;
  }

  return {
    sources,
    templatesTotal: templates.length,
    templatesChecked: chosen.length,
    templatesWithoutVersion: withoutVersion,
  };
}

/** Result of reading the bindings of one version. */
export type ScanResult =
  | { readonly status: 'success'; readonly data: PermitBindings }
  | { readonly status: 'error'; readonly error: unknown };

/** List row: a binding together with the version it belongs to. */
export interface BindingRow {
  readonly key: string;
  readonly source: ScanSource;
  readonly binding: PermitBinding;
}

/** Summary of reading across the whole plan. */
export interface ScanOutcome {
  readonly rows: readonly BindingRow[];
  /** Versions whose bindings could not be read (a row error does not break the list). */
  readonly failed: readonly { readonly source: ScanSource; readonly error: unknown }[];
  /** How many versions have already answered (success or error). */
  readonly settled: number;
  readonly total: number;
  readonly done: boolean;
}

/** Collects rows and errors from the current results; versions not read yet are simply not included. */
export function collectOutcome(
  sources: readonly ScanSource[],
  results: ReadonlyMap<string, ScanResult>,
): ScanOutcome {
  const rows: BindingRow[] = [];
  const failed: { source: ScanSource; error: unknown }[] = [];
  let settled = 0;

  for (const source of sources) {
    const result = results.get(source.key);
    if (result === undefined) continue;

    settled += 1;
    if (result.status === 'error') {
      failed.push({ source, error: result.error });
      continue;
    }

    for (const binding of result.data.items) {
      rows.push({ key: `${source.key}:${binding.code}`, source, binding });
    }
  }

  return { rows, failed, settled, total: sources.length, done: settled >= sources.length };
}

/** List filter: search and mode; the strip indicator (`rows`, `draft`). */
export interface BindingFilter {
  readonly needle: string;
  readonly mode: string;
  readonly stat: string | null;
}

/** Whether the row passes the strip indicator. */
export function matchesStat(row: BindingRow, stat: string | null): boolean {
  if (stat === 'rows') return row.binding.mode === 'Rows';
  if (stat === 'draft') return row.source.kind === 'Draft';

  return true;
}

/**
 * Case-insensitive search over what is visible in the row: binding codes, sheet tables and permit tables, permit type,
 * template code and name. Searching by what is not on screen would find rows «for no reason».
 */
export function filterRows(rows: readonly BindingRow[], filter: BindingFilter): BindingRow[] {
  const needle = filter.needle.trim().toLocaleLowerCase();

  return rows.filter((row) => {
    if (filter.mode.length > 0 && row.binding.mode !== filter.mode) return false;
    if (!matchesStat(row, filter.stat)) return false;
    if (needle.length === 0) return true;

    const haystack = [
      row.binding.code,
      row.binding.sheetTableCode,
      row.binding.permitTypeCode,
      row.binding.permitTableCode,
      row.source.templateCode,
      row.source.templateName,
    ]
      .join(' ')
      .toLocaleLowerCase();

    return haystack.includes(needle);
  });
}

/** Strip indicators above the table (over everything read, not over the filtered). */
export function rowStats(rows: readonly BindingRow[]): { all: number; rows: number; draft: number } {
  return {
    all: rows.length,
    rows: rows.filter((row) => matchesStat(row, 'rows')).length,
    draft: rows.filter((row) => matchesStat(row, 'draft')).length,
  };
}

/** Modes the server returns (`PermitBindingDto.mode`). */
export const BindingModes: readonly string[] = ['Rows', 'Formulas'];

/** Binding screen address: the code is a segment, the version and template are parameters (a binding is uniquely defined by the pair «version, code»). */
export function bindingDetailPath(row: Pick<BindingRow, 'binding' | 'source'>): string {
  return `${PermitsPaths.bindings}/${encodeURIComponent(row.binding.code)}?template=${String(row.source.templateId)}&version=${String(row.source.versionId)}`;
}

/** Where the binding is edited: the Permit tab of the template version. */
export function templateEditorPath(templateId: number, versionId: number): string {
  return `/admin/templates/${String(templateId)}/versions/${String(versionId)}?tab=permit`;
}

function positiveInt(raw: string | null): number | null {
  if (raw === null || !/^\d+$/.test(raw)) return null;

  const value = Number(raw);

  return Number.isSafeInteger(value) && value > 0 ? value : null;
}

/** Binding screen parameters from the address; `null` — the link is incomplete or corrupted. */
export function parseBindingLocation(
  params: URLSearchParams,
): { readonly templateId: number; readonly versionId: number } | null {
  const templateId = positiveInt(params.get('template'));
  const versionId = positiveInt(params.get('version'));

  return templateId === null || versionId === null ? null : { templateId, versionId };
}
