import type { JSX } from 'react';
import { Badge, MultiSelect, Text, TextInput } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { EcrApiError, apiFetch } from '@/api/client';
import type { GrantableProject, GrantableSheet, RoleScopeDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import './scopeFields.css';

/**
 * Scope of a role assignment by projects (ФВ-6.14) — shared by the user
 * roles form and group assignments.
 *
 * ⚠ An empty list here means "all projects" (no scope is sent to the server then).
 * The server does not accept an empty scope (`422`): a role that applies nowhere is
 * not what the administrator meant by leaving the field empty.
 */

/** Project reference list for choosing a scope — the same as in the grant (D-207 p.2). */
export function useGrantableProjects(enabled: boolean): {
  readonly projects: readonly GrantableProject[];
  readonly failed: boolean;
} {
  // ⚠ The key and the response shape are the same as in `ResourcePicker`: divergent keys
  // for the same data are a known defect class.
  const query = useQuery({
    queryKey: ['security', 'projects'],
    queryFn: () => apiFetch<GrantableProject[]>('/api/v1/security/projects'),
    enabled,
  });

  const projects = Array.isArray(query.data)
    ? query.data.filter(
        (p): p is GrantableProject =>
          typeof p === 'object' && p !== null && typeof p.id === 'number' && typeof p.code === 'string',
      )
    : [];

  return { projects, failed: query.isError };
}

function projectLabel(project: GrantableProject): string {
  const name = localized(project.nameL10n);
  return name.length > 0 && name !== project.code ? `${name} (${project.code})` : project.code;
}

/**
 * Options of the project multi-select.
 *
 * ⚠ A scope project that is absent from the reference list (the list did not load or
 * there is no right to it) stays selected under its number: it has no right to vanish from the
 * field — saving would then silently narrow the scope.
 */
function projectOptions(
  projects: readonly GrantableProject[],
  selectedIds: readonly number[],
): { value: string; label: string }[] {
  const known = projects.map((p) => ({ value: String(p.id), label: projectLabel(p) }));
  const missing = selectedIds
    .filter((id) => !projects.some((p) => p.id === id))
    .map((id) => ({ value: String(id), label: `#${String(id)}` }));

  return [...known, ...missing];
}

/** Project name for the label; one unknown to the reference list — under its number. */
function projectName(projects: readonly GrantableProject[], id: number): string {
  const known = projects.find((p) => p.id === id);

  return known === undefined ? `#${String(id)}` : projectLabel(known);
}

/**
 * ✎ ux-tester-b48-meds AC-6: the role of an all-administrator (`Document.AdministerAll`) is not narrowed by scope (server: 422
 * `ECR-REQ-0422`), so the scope field for it is a hint, not a field that looks editable.
 */
export function isAdministratorRole(role: { readonly permissions: readonly string[] } | undefined): boolean {
  return (role?.permissions ?? []).includes('Document.AdministerAll');
}

/**
 * ✎ P-1201-LIMITS: the role of a supervisor or owner's deputy (`Document.ViewAll` together with `ApproveAny` or `ActAsDeputy`). In owner
 * mode it also applies to the selected sheets and months — the form explains what exactly the scope opens up.
 */
export function isDocumentRole(role: { readonly permissions: readonly string[] } | undefined): boolean {
  const permissions = role?.permissions ?? [];

  return (
    permissions.includes('Document.ViewAll') &&
    (permissions.includes('Document.ApproveAny') || permissions.includes('Document.ActAsDeputy'))
  );
}

/**
 * Scope of one role in the form (D-214): projects, sheet codes and period boundaries
 * AS TEXT, as typed (`2026-01`), — so that unfinished input is not lost.
 * Empty — "all".
 */
export interface ScopeEntry {
  readonly projects: readonly number[];
  readonly sheets: readonly string[];
  readonly from: string;
  readonly to: string;
  /**
   * ✎ project-window (year transition, variant B): the OWN period boundaries of individual projects (key — project Id). They are set by
   * the year transition (the successor gets the predecessor's boundaries shifted by a year); the form shows them and returns them to the server UNCHANGED —
   * otherwise saving would silently remove its boundaries from the successor. A project without an entry takes the shared `from`/`to`.
   */
  readonly projectPeriods?: ProjectPeriods | undefined;
}

/** Own period boundaries of the scope's projects: project Id → period keys (`202701`). */
export type ProjectPeriods = Readonly<Record<string, { readonly from?: number | null; readonly to?: number | null }>>;

/** Own boundaries only of the projects remaining in the scope; `undefined` — none. */
function keptProjectPeriods(
  own: ProjectPeriods | null | undefined,
  projectIds: readonly number[],
): ProjectPeriods | undefined {
  if (own === null || own === undefined) return undefined;

  const kept = Object.entries(own).filter(([id]) => projectIds.includes(Number(id)));

  return kept.length === 0
    ? undefined
    : Object.fromEntries(kept.map(([id, b]) => [id, { from: b.from ?? null, to: b.to ?? null }]));
}

export const EmptyScope: ScopeEntry = { projects: [], sheets: [], from: '', to: '' };

/** Period key (`202601`) in human form (`2026-01`). */
export function formatPeriod(key: number | null | undefined): string {
  if (key === null || key === undefined) return '';

  return `${String(Math.floor(key / 100))}-${String(key % 100).padStart(2, '0')}`;
}

/**
 * Period boundary from text: `2026-01`, `2026/1` or `202601` → `202601`;
 * empty — `null` (open boundary); not a period — `undefined`.
 */
export function parsePeriod(text: string): number | null | undefined {
  const trimmed = text.trim();
  if (trimmed.length === 0) return null;

  const match = /^(\d{4})\s*[-./]?\s*(\d{1,2})$/.exec(trimmed);
  if (match === null) return undefined;

  const year = Number(match[1]);
  const sequence = Number(match[2]);

  return year >= 1900 && sequence >= 1 && sequence <= 99 ? year * 100 + sequence : undefined;
}

/**
 * Whether the scope can be sent: the boundaries are periods, "from" is not later than "to".
 *
 * ⛔ L9-11: without projects the scope is not narrowed at all (`scopeToDto` → `null`), and the period fields
 * are disabled — so text left in them is not validated. Before this, `2026-1x` in a disabled field after removing
 * all projects blocked "Save"/"Assign", and the field could not be fixed.
 */
export function scopeValid(entry: ScopeEntry): boolean {
  if (entry.projects.length === 0) return true;

  const from = parsePeriod(entry.from);
  const to = parsePeriod(entry.to);

  return from !== undefined && to !== undefined && (from === null || to === null || from <= to);
}

/** Scope from the server response into the form; `null` — the role applies everywhere. */
export function scopeFromDto(dto: RoleScopeDto | null | undefined): ScopeEntry {
  if (dto === null || dto === undefined) return EmptyScope;

  const own = keptProjectPeriods(dto.projectPeriods, dto.projects);

  return {
    projects: dto.projects,
    sheets: dto.sheets ?? [],
    from: formatPeriod(dto.periods?.from),
    to: formatPeriod(dto.periods?.to),
    ...(own !== undefined && { projectPeriods: own }),
  };
}

/**
 * Scope for the server; `null` — no scope (empty projects — all projects).
 *
 * ⚠ Unset sheets and periods are not sent at all: a scope with projects only is
 * literally the same as before D-214. Sheets and periods without projects make no sense —
 * without projects the scope is not sent in any way.
 */
export function scopeToDto(entry: ScopeEntry): RoleScopeDto | null {
  if (entry.projects.length === 0) return null;

  const from = parsePeriod(entry.from) ?? null;
  const to = parsePeriod(entry.to) ?? null;
  // ⛔ Variant B: the own boundaries of the projects remaining in the scope go back to the server verbatim; the boundaries of a removed project are not sent.
  const own = keptProjectPeriods(entry.projectPeriods, entry.projects);

  return {
    projects: [...entry.projects].sort((a, b) => a - b),
    ...(entry.sheets.length > 0 && { sheets: [...entry.sheets].sort() }),
    ...((from !== null || to !== null) && { periods: { from, to } }),
    ...(own !== undefined && { projectPeriods: own }),
  };
}

/** Sheets of the current template versions of projects — the reference for a scope by sheets (D-214). */
export function useProjectSheets(enabled: boolean): { readonly sheets: readonly GrantableSheet[] } {
  const query = useQuery({
    queryKey: ['security', 'project-sheets'],
    queryFn: () => apiFetch<GrantableSheet[]>('/api/v1/security/project-sheets'),
    enabled,
  });

  const sheets = Array.isArray(query.data)
    ? query.data.filter(
        (s): s is GrantableSheet =>
          typeof s === 'object' && s !== null && typeof s.projectId === 'number' && typeof s.code === 'string',
      )
    : [];

  return { sheets };
}

/**
 * Sheet options: sheet codes of the SELECTED projects (the same code in several
 * projects — one option). A selected code that is not in the reference list stays
 * under its own code — for the same reason as the project in `projectOptions`.
 */
function sheetOptions(
  sheets: readonly GrantableSheet[],
  projectIds: readonly number[],
  selected: readonly string[],
): { value: string; label: string }[] {
  const result = new Map<string, string>();

  for (const sheet of sheets) {
    if (!projectIds.includes(sheet.projectId) || result.has(sheet.code)) continue;

    const name = localized(sheet.nameL10n);
    result.set(sheet.code, name.length > 0 && name !== sheet.code ? `${name} (${sheet.code})` : sheet.code);
  }

  for (const code of selected) {
    if (!result.has(code)) result.set(code, code);
  }

  return [...result].map(([value, label]) => ({ value, label }));
}

/**
 * Three simple scope fields of one role: "Projects", "Sheets", "Periods from … to …".
 * An empty field — "all"; sheets and periods narrow the role within the selected
 * projects, so without projects they are disabled.
 */
export function ScopeFields({
  value,
  onChange,
  projects,
  sheets,
  suffix,
  hint,
  error,
  documentRole = false,
}: {
  value: ScopeEntry;
  onChange: (next: ScopeEntry) => void;
  projects: readonly GrantableProject[];
  sheets: readonly GrantableSheet[];
  /** Addition to the field label (role code) when the form has several roles. */
  suffix?: string | undefined;
  /** Hint under the projects field. */
  hint?: string | undefined;
  error?: string | undefined;
  /** Role of a supervisor or deputy (`isDocumentRole`): under the sheets — what exactly the scope opens up. */
  documentRole?: boolean | undefined;
}): JSX.Element {
  // ⚠ The key is a literal in every `t` call (guard `EndpointCoverageTests`).
  const label = (text: string): string => (suffix === undefined ? text : `${text} · ${suffix}`);
  const narrowing = value.projects.length > 0;
  const from = parsePeriod(value.from);
  const to = parsePeriod(value.to);
  const reversed = typeof from === 'number' && typeof to === 'number' && from > to;
  const ownPeriods = Object.entries(keptProjectPeriods(value.projectPeriods, value.projects) ?? {});

  return (
    <div className="ecr-scope-fields" data-testid="scope-fields">
      <MultiSelect
        className="ecr-scope-projects"
        label={label(t('security.scopeProjects'))}
        placeholder={narrowing ? undefined : t('security.scopeAllProjects')}
        description={hint}
        data={projectOptions(projects, value.projects)}
        value={value.projects.map(String)}
        onChange={(values) => onChange({ ...value, projects: values.map(Number) })}
        searchable
        clearable
        error={error}
      />
      <div className="ecr-scope-row" data-testid="scope-row">
        <MultiSelect
          label={label(t('security.scopeSheets'))}
          placeholder={value.sheets.length === 0 ? t('security.scopeAllSheets') : undefined}
          description={
            !narrowing
              ? t('security.scopeNarrowingNeedsProjects')
              : documentRole
                ? t('security.scopeDocumentRoleHint')
                : undefined
          }
          data={sheetOptions(sheets, value.projects, value.sheets)}
          value={[...value.sheets]}
          onChange={(values) => onChange({ ...value, sheets: values })}
          disabled={!narrowing}
          searchable
          clearable
        />
        <TextInput
          label={label(t('security.scopePeriodFrom'))}
          description={t('security.scopePeriodHint')}
          placeholder={t('security.scopeAllPeriods')}
          value={value.from}
          onChange={(event) => onChange({ ...value, from: event.currentTarget.value })}
          disabled={!narrowing}
          // ⚠ L9-11: a disabled field is not validated (see `scopeValid`) — and there is no error next to it.
          error={narrowing && from === undefined ? t('security.scopePeriodInvalid') : undefined}
        />
        <TextInput
          label={label(t('security.scopePeriodTo'))}
          description={t('security.scopePeriodHint')}
          placeholder={t('security.scopeAllPeriods')}
          value={value.to}
          onChange={(event) => onChange({ ...value, to: event.currentTarget.value })}
          disabled={!narrowing}
          error={
            !narrowing
              ? undefined
              : to === undefined
                ? t('security.scopePeriodInvalid')
                : reversed
                  ? t('security.scopePeriodOrder')
                  : undefined
          }
        />
      </div>
      {ownPeriods.length > 0 && (
        // ✎ Variant B of the year transition: the projects' own boundaries are read-only; they are saved together with the scope unchanged.
        <div data-testid="scope-project-periods">
          <Text size="xs" c="dimmed">
            {t('security.scopeProjectPeriods')}
          </Text>
          {ownPeriods.map(([id, bounds]) => (
            <Text size="xs" key={id} data-scope-project-period={id}>
              {projectName(projects, Number(id))}: {formatPeriod(bounds.from) || '…'} – {formatPeriod(bounds.to) || '…'}
            </Text>
          ))}
        </div>
      )}
    </div>
  );
}

/** Scope in a table row: project names or "all projects"; sheets and periods — when narrowed. */
export function ScopeSummary({
  projectIds,
  projects,
  sheets,
  periods,
}: {
  projectIds: readonly number[] | null | undefined;
  projects: readonly GrantableProject[];
  sheets?: readonly string[] | null | undefined;
  periods?: RoleScopeDto['periods'] | undefined;
}): JSX.Element {
  if (projectIds === null || projectIds === undefined) {
    return (
      <Badge variant="light" color="gray" data-scope="all">
        {t('security.scopeAllProjects')}
      </Badge>
    );
  }

  // ⛔ An empty list from the server — the scope was not parsed, the role applies
  // NOWHERE. "All projects" here would be untrue in the direction of broader rights.
  if (projectIds.length === 0) {
    return (
      <Text size="sm" c="statusWarning" data-scope="nowhere">
        {t('security.scopeNowhere')}
      </Text>
    );
  }

  const hasSheets = sheets !== null && sheets !== undefined && sheets.length > 0;
  const hasPeriods =
    periods !== null && periods !== undefined && (periods.from != null || periods.to != null);

  return (
    <>
      <Text size="sm" data-scope="projects">
        {projectOptions(projects, projectIds)
          .filter((option) => projectIds.includes(Number(option.value)))
          .map((option) => option.label)
          .join(', ')}
      </Text>
      {hasSheets && (
        <Text size="xs" c="dimmed" data-scope="sheets">
          {t('security.scopeSheetsSummary', { sheets: sheets.join(', ') })}
        </Text>
      )}
      {hasPeriods && (
        <Text size="xs" c="dimmed" data-scope="periods">
          {t('security.scopePeriodsSummary', {
            from: formatPeriod(periods.from) || '…',
            to: formatPeriod(periods.to) || '…',
          })}
        </Text>
      )}
    </>
  );
}

/**
 * ⛔ A role narrowed by sheets or periods opens the documents of its projects,
 * but gives no rights on the whole project (calculations, reports, creating and deleting
 * a document, management) anywhere — the server does not take them from such a role.
 */
export function ScopeNarrowedWarning(): JSX.Element {
  return (
    <Text size="sm" c="statusWarning" mt="xs" data-scope-narrowed-warning>
      {t('security.scopeNarrowedWarning')}
    </Text>
  );
}

/**
 * ⛔ A role with a scope gives no GLOBAL rights (`Security.*`, `Template.*`,
 * `Registry.*` etc.) — they are not tied to a project, and the server does not take them from such
 * a role. Without a warning the administrator would limit a role to a project and
 * wonder where template management went.
 */
export function ScopeGlobalWarning(): JSX.Element {
  return (
    <Text size="sm" c="statusWarning" mt="xs" data-scope-warning>
      {t('security.scopeGlobalWarning')}
    </Text>
  );
}

/**
 * Server failure about the scope: `403 noProjectManageGrant` (no `Manage` on
 * the project) or `422` with the role code. `null` — a failure about something else.
 */
export function scopeProblem(error: unknown): { roleCode: string | null; projectId: number | null } | null {
  if (!(error instanceof EcrApiError)) return null;

  const ext = error.problem.extensions2 ?? {};
  const projectId = ext['projectId'] === undefined ? null : Number(ext['projectId']);
  const roleCode = typeof ext['code'] === 'string' ? ext['code'] : null;

  if (error.problem.status === 403 && ext['messageKey'] === 'err.ECR-AUTH-0403.noProjectManageGrant') {
    return { roleCode, projectId };
  }

  if (error.problem.status === 422 && roleCode !== null) {
    return { roleCode, projectId };
  }

  return null;
}
