import type { JSX } from 'react';
import { Group, Select } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { templatesListQuery, templateVersionsQuery } from '@/features/templates/templateQueries';
import type {
  GrantableProject,
  RegistryDefDto,
  TemplateStructureDto,
} from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import type { ResourceKind } from './grantLabels';

/**
 * Choosing a grant resource by NAME (audit U6) instead of a bare `NumberInput`.
 *
 * ⛔ Until then the administrator typed an internal id, and a one-digit mistake
 * opened access to SOMEONE ELSE'S resource — silently: the name appeared only after
 * saving.
 *
 * ⚠ Sheet/table/column are chosen by a cascade «template → version → sheet →
 * table → column», not «project → sheet»: `SheetDef`/`TableDef`/`ColumnDef`
 * belong to the TEMPLATE VERSION (`ListResourceGrantsHandler`, Q-299), and the path through
 * a project (`/projects/{id}/document-template`) requires `Document.Create` and
 * a `Write` grant on the project itself — a security administrator usually does not have it.
 *
 * ⚠ The cache keys are the same as on other screens, and with the same response
 * shape (`queryKeys.templates.*`, `queryKeys.registries.list()`):
 * divergent cache keys for the same data are a known defect class. Projects are
 * a separate catalog with their own key (see below, D-207 item 2).
 */

/** Intermediate cascade levels — the draft row state, not sent to the server. */
export interface PickPath {
  readonly templateId: number | null;
  readonly versionId: number | null;
  readonly sheetId: number | null;
  readonly tableId: number | null;
}

export const EmptyPath: PickPath = { templateId: null, versionId: null, sheetId: null, tableId: null };

interface PickResult {
  /** `0` — the resource is not yet chosen to the end. */
  readonly resourceId: number;
  /** Code of the chosen resource — the same shape as `resourceName` from the server. */
  readonly code: string | null;
  readonly path: PickPath;
}

interface ResourcePickerProps {
  readonly index: number;
  readonly kind: ResourceKind;
  readonly resourceId: number;
  readonly path: PickPath;
  readonly onChange: (next: PickResult) => void;
  /** View only (simulation, `L9-18`): the fields show the choice but do not change. */
  readonly readOnly?: boolean;
}

/** Cascade depth inside the version structure: sheet 1, table 2, column 3. */
function structureDepth(kind: ResourceKind): number {
  if (kind === 'Sheet') return 1;
  if (kind === 'Table') return 2;
  if (kind === 'Column') return 3;
  return 0;
}

function nameWithCode(name: string, code: string): string {
  return name.length > 0 && name !== code ? `${name} (${code})` : code;
}

/**
 * A1-05: `403` on the «template → version → structure» chain is a lack of `Template.View`
 * (the security admin `BootstrapAdministrator` does not have it), and the generic «failed to
 * load» does not name the cause. For `403` — a separate sentence naming the permission;
 * other refusals stay «failed to load». Only for the choice in a template:
 * projects and registries have other permissions.
 */
function loadErrorText(cause: unknown): string {
  const forbidden = cause instanceof EcrApiError && cause.problem.status === 403;
  return forbidden ? t('grants.pickerForbidden') : t('grants.pickerLoadFailed');
}

function idOrNull(value: string | null): number | null {
  return value === null ? null : Number(value);
}

function selected(id: number): string | null {
  return id > 0 ? String(id) : null;
}

export function ResourcePicker({
  index,
  kind,
  resourceId,
  path,
  onChange,
  readOnly = false,
}: ResourcePickerProps): JSX.Element {
  const depth = structureDepth(kind);
  const inTemplate = depth > 0;
  const n = index + 1;

  /*
   * ⛔ D-207 item 2 (human decision 2026-09-29, option B): the project catalog for
   * a grant is `GET /security/projects` (code and name of ALL projects, permission
   * `Security.ManageRoles`), not `GET /projects`. The latter filters by grants and
   * requires `Document.View`, so a security administrator without grants saw here
   * an empty choice and could not issue a grant on a project to anyone. The grants panel
   * exists only under `Security.ManageRoles` (without it the server does not return the
   * grants themselves), so there is no separate «without permission» branch here.
   *
   * ⚠ The cache key is its own, not `['projects']`: a different response shape (an array
   * of `{id, code, nameL10n}`, not a `ProjectSummary` page), and a shared key
   * for different shapes is a known defect class.
   */
  const projects = useQuery({
    queryKey: ['security', 'projects'],
    queryFn: () => apiFetch<GrantableProject[]>('/api/v1/security/projects'),
    enabled: kind === 'Project',
  });

  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled: kind === 'Registry',
  });

  // ⛔ PSS-19c: all templates and versions, not the first 100 silently (`templateQueries.ts`).
  const templates = useQuery({ ...templatesListQuery, enabled: inTemplate });

  const versions = useQuery({
    ...templateVersionsQuery(path.templateId ?? undefined),
    enabled: inTemplate && path.templateId !== null,
  });

  const structure = useQuery({
    queryKey: queryKeys.templates.version(path.versionId ?? 0),
    queryFn: () =>
      apiFetch<TemplateStructureDto>(`/api/v1/template-versions/${String(path.versionId)}/structure`),
    enabled: inTemplate && path.versionId !== null,
  });

  // ⚠ `aria-label` is set on each field explicitly, not in shared props: that way
  // the FR-14.20 lint sees it.
  const aria = (label: string): string => `${label} ${n}`;
  const common = (label: string, failed: boolean, cause?: unknown) => ({
    size: 'xs' as const,
    miw: 150,
    searchable: !readOnly,
    clearable: !readOnly,
    readOnly,
    placeholder: label,
    nothingFoundMessage: t('grants.pickerNothingFound'),
    ...(failed ? { error: loadErrorText(cause) } : {}),
  });

  if (kind === 'Project') {
    const items = projects.data ?? [];

    return (
      <Select
        {...common(t('grants.pickerProject'), Boolean(projects.error))}
        aria-label={aria(t('grants.pickerProject'))}
        data={items.map((p) => ({ value: String(p.id), label: nameWithCode(localized(p.nameL10n), p.code) }))}
        value={selected(resourceId)}
        onChange={(value) => {
          const id = idOrNull(value);
          onChange({ resourceId: id ?? 0, code: items.find((p) => p.id === id)?.code ?? null, path });
        }}
      />
    );
  }

  if (kind === 'Registry') {
    const items = registries.data ?? [];

    return (
      <Select
        {...common(t('grants.pickerRegistry'), Boolean(registries.error))}
        aria-label={aria(t('grants.pickerRegistry'))}
        data={items.map((r) => ({ value: String(r.id), label: nameWithCode(localized(r.nameL10n), r.code) }))}
        value={selected(resourceId)}
        onChange={(value) => {
          const id = idOrNull(value);
          onChange({ resourceId: id ?? 0, code: items.find((r) => r.id === id)?.code ?? null, path });
        }}
      />
    );
  }

  const sheets = structure.data?.sheets ?? [];
  const sheet = sheets.find((s) => s.id === path.sheetId);
  const table = sheet?.tables.find((tb) => tb.id === path.tableId);

  // An intermediate level only stores the path; the final one sets the id and code of the resource.
  const pick = (level: number, id: number | null, code: string | undefined, next: PickPath): void => {
    const final = level === depth;
    onChange({ resourceId: final ? (id ?? 0) : 0, code: final && id !== null ? (code ?? null) : null, path: next });
  };

  return (
    <Group gap="xs" wrap="wrap">
      <Select
        {...common(t('grants.pickerTemplate'), Boolean(templates.error), templates.error)}
        aria-label={aria(t('grants.pickerTemplate'))}
        data={[...(templates.data?.items ?? []).map((tp) => ({ value: String(tp.id), label: tp.code })), ...truncatedOption(templates.data)]}
        value={path.templateId === null ? null : String(path.templateId)}
        onChange={(value) => pick(-1, null, undefined, { ...EmptyPath, templateId: idOrNull(value) })}
      />
      <Select
        {...common(t('grants.pickerVersion'), Boolean(versions.error), versions.error)}
        aria-label={aria(t('grants.pickerVersion'))}
        disabled={path.templateId === null}
        data={[...(versions.data?.items ?? []).map((v) => ({ value: String(v.id), label: v.version })), ...truncatedOption(versions.data)]}
        value={path.versionId === null ? null : String(path.versionId)}
        onChange={(value) =>
          pick(0, null, undefined, { ...EmptyPath, templateId: path.templateId, versionId: idOrNull(value) })
        }
      />
      <Select
        {...common(t('grants.pickerSheet'), Boolean(structure.error), structure.error)}
        aria-label={aria(t('grants.pickerSheet'))}
        disabled={path.versionId === null}
        data={sheets.map((s) => ({ value: String(s.id), label: nameWithCode(localized(s.nameL10n), s.code) }))}
        value={depth === 1 ? selected(resourceId) : path.sheetId === null ? null : String(path.sheetId)}
        onChange={(value) => {
          const id = idOrNull(value);
          pick(1, id, sheets.find((s) => s.id === id)?.code, { ...path, sheetId: id, tableId: null });
        }}
      />
      {depth >= 2 && (
        <Select
          {...common(t('grants.pickerTable'), false)}
          aria-label={aria(t('grants.pickerTable'))}
          disabled={sheet === undefined}
          data={(sheet?.tables ?? []).map((tb) => ({
            value: String(tb.id),
            label: nameWithCode(localized(tb.nameL10n), tb.code),
          }))}
          value={depth === 2 ? selected(resourceId) : path.tableId === null ? null : String(path.tableId)}
          onChange={(value) => {
            const id = idOrNull(value);
            pick(2, id, sheet?.tables.find((tb) => tb.id === id)?.code, { ...path, tableId: id });
          }}
        />
      )}
      {depth >= 3 && (
        <Select
          {...common(t('grants.pickerColumn'), false)}
          aria-label={aria(t('grants.pickerColumn'))}
          disabled={table === undefined}
          data={(table?.columns ?? []).map((c) => ({
            value: String(c.id),
            label: nameWithCode(localized(c.headerL10n), c.code),
          }))}
          value={selected(resourceId)}
          onChange={(value) => {
            const id = idOrNull(value);
            pick(3, id, table?.columns.find((c) => c.id === id)?.code, path);
          }}
        />
      )}
    </Group>
  );
}
