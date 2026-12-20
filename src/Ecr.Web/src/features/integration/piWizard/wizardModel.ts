import type { components } from '@/api/schema';
import type { CatalogKind } from '@/features/mapping/piafCatalogApi';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import type { PiColumnRole } from '../piObjectsApi';
import type { SetSourceEntityColumnsBody } from '../sourceEntityApi';

/*
 * The "Add PI data" wizard (integ-pi-source-wizard, link 6; layout 11.12, screens 2–5). A pure model: PI object choice,
 * columns with roles, where to write, schedule. The column invariants are the same as in `SourceEntity.ConfigureColumns` on the server:
 * the person sees the problem before "Create", not a `422` after.
 */

/** Read method (`SourceReadMethod`). */
export type ReadMethod = Exclude<components['schemas']['SourceReadMethod'], null>;
/** Column role without "do not read" (an unselected column is simply not stored). */
export type ColumnRole = Exclude<PiColumnRole, null>;
export type SourceEntityKind = components['schemas']['SourceEntityKind'];

/** Roles in display order in the choice. */
export const ColumnRoles: readonly ColumnRole[] = ['Key', 'Start', 'End', 'ChangedAt', 'Dimension', 'Value', 'Text'];

/** What is chosen in step 1: an RTQP view, an AF template or a custom query. */
export interface PickedObject {
  readonly method: ReadMethod;
  /** Kind of the entity that will be created. */
  readonly kind: SourceEntityKind;
  /** Entity code: the name of the view or template; for a query — the name the person gave. */
  readonly code: string;
  readonly displayName: string | null;
  /** Catalog path (may be navigational `?…` — it does not go into the entity). */
  readonly path: string | null;
  /** Text of the custom query (`Sql` only). */
  readonly sql: string | null;
  /**
   * ✎ all1217-pi-data-flow: what exactly the person chose in the AF tree under a template — an element and/or an attribute. An attribute does not go on its own
   * (human Q2): a TEMPLATE is created, and the chosen attribute is marked in step 2; an element — the focus of checking on real
   * values. None — the template itself is chosen.
   */
  readonly focus?: PickedFocus | undefined;
}

/** Focus of the choice in the AF tree. */
export interface PickedFocus {
  /** `ID` of the AF element (`null` — a template attribute without an element is chosen). */
  readonly elementId: string | null;
  readonly elementName: string | null;
  /** Attribute (`null` — an element is chosen). */
  readonly attribute: string | null;
  /** Attribute value type from the catalog (for the default role). */
  readonly dataType: string | null;
}

/** Chain of owners of the chosen one: `template › element › attribute`. */
export function chainOf(picked: Pick<PickedObject, 'code' | 'focus'>): string {
  return [picked.code, picked.focus?.elementName ?? null, picked.focus?.attribute ?? null]
    .filter((part): part is string => part !== null && part.length > 0)
    .join(' › ');
}

/** Kind of the chosen one for the badge: attribute / element / the object itself. */
export function focusKind(picked: Pick<PickedObject, 'kind' | 'focus'>): CatalogKind {
  const focus = picked.focus;
  if (focus === undefined) return picked.kind;
  if (focus.attribute !== null) {
    if (picked.kind === 'EventTemplate') return 'EventTemplateAttribute';

    return focus.elementId === null ? 'TemplateAttribute' : 'Attribute';
  }
  if (focus.elementId !== null) return 'Element';

  return picked.kind;
}

/**
 * Step 2 columns with focus: the attribute chosen in the tree is already marked (role — by type), the rest — as the server suggested.
 */
export function withFocus<T extends { readonly name: string; readonly dataType: string | null; readonly suggestedRole: PiColumnRole }>(
  columns: readonly T[],
  focus: PickedFocus | undefined,
): T[] {
  const attribute = focus?.attribute ?? null;
  if (attribute === null) return [...columns];

  return columns.map((column) =>
    column.name.toLowerCase() === attribute.toLowerCase() && column.suggestedRole === null
      ? { ...column, suggestedRole: fallbackRole(column.dataType ?? focus?.dataType ?? null) }
      : column,
  );
}

/** A column in step 2. */
export interface WizardColumn {
  readonly name: string;
  readonly dataType: string | null;
  /** Sample value from PI (the first non-empty row of the preview); `null` — none. */
  readonly example: string | null;
  readonly selected: boolean;
  readonly role: ColumnRole;
  readonly ecrName: string;
}

/** Where to write (step 3): A — external calculation, B — reference, C — document cells. */
export type Destination = 'Calc' | 'Registry' | 'Cells';

/** Read frequency (step 4). */
export type ReadEvery = 'Hourly' | 'Daily' | 'Manual';

/** Quartz cron by frequency; `null` — manual only (no schedule is created). */
export function cronOf(every: ReadEvery): string | null {
  switch (every) {
    case 'Hourly':
      return '0 0 * * * ?';
    case 'Daily':
      return '0 0 6 * * ?';
    case 'Manual':
      return null;
  }
}

/** Collection window back (days) from the "load history from" date; server limits — 1…366. */
export function lookbackDaysFrom(fromIso: string | null, now: Date = new Date()): number | null {
  if (fromIso === null || fromIso.length === 0) return null;
  const from = new Date(`${fromIso}T00:00:00Z`);
  if (Number.isNaN(from.getTime())) return null;
  const days = Math.ceil((now.getTime() - from.getTime()) / 86_400_000);

  return Math.min(MaxLookbackDays, Math.max(1, days));
}

/** Ceiling of the schedule depth on the server (`lookbackDays` 1–366). */
export const MaxLookbackDays = 366;

/** "History from" is deeper than the schedule ceiling: the schedule will read only the last 366 days — this is shown, not silent. */
export function lookbackCapped(fromIso: string | null, now: Date = new Date()): boolean {
  if (fromIso === null || fromIso.length === 0) return false;
  const from = new Date(`${fromIso}T00:00:00Z`);
  if (Number.isNaN(from.getTime())) return false;

  return Math.ceil((now.getTime() - from.getTime()) / 86_400_000) > MaxLookbackDays;
}

/** Entity kind for the chosen catalog item. */
export function entityKindOf(kind: CatalogKind): SourceEntityKind | null {
  switch (kind) {
    case 'TemplateView':
    case 'EventTemplate':
    case 'ElementTemplate':
      return kind;
    default:
      return null;
  }
}

/** Read method for the catalog item kind. */
export function methodOf(kind: SourceEntityKind): ReadMethod {
  return kind === 'TemplateView' ? 'View' : 'Template';
}

/** Whether the entity kind is events (the Start role is needed; the event month is by Start, human decision 11.12). */
export function needsStart(picked: Pick<PickedObject, 'method' | 'kind'>): boolean {
  return picked.method === 'View' || picked.method === 'Sql' || picked.kind === 'EventTemplate';
}

const NumericType = /int|decimal|numeric|float|double|real|single|money/i;
const DateType = /date|time/i;

/** Default role for a column without a server hint. */
export function fallbackRole(dataType: string | null): ColumnRole {
  if (dataType !== null && NumericType.test(dataType)) return 'Value';

  return 'Text';
}

/**
 * Name in ECR by column name: Latin letters, digits and `_`; spaces and the rest are removed. Empty — `Column`.
 * ⚠ The server accepts 1…128 characters without control ones; these rules are so the name suits as a stream field name.
 */
export function ecrNameOf(name: string): string {
  const cleaned = name.replace(/[^\p{L}\p{N}_]+/gu, '');

  return (cleaned.length > 0 ? cleaned : 'Column').slice(0, 128);
}

/** Initial columns: those for which the server suggested a role are chosen (ID → Key, StartTime → Start, Modified → ChangedAt). */
export function initialColumns(
  source: readonly { readonly name: string; readonly dataType: string | null; readonly suggestedRole: PiColumnRole }[],
  examples: ReadonlyMap<string, string | null>,
): WizardColumn[] {
  const used = new Set<string>();

  return source.map((column) => {
    let ecrName = ecrNameOf(column.name);
    for (let n = 2; used.has(ecrName.toLowerCase()); n++) ecrName = `${ecrNameOf(column.name)}${String(n)}`;
    used.add(ecrName.toLowerCase());

    return {
      name: column.name,
      dataType: column.dataType,
      example: examples.get(column.name) ?? null,
      selected: column.suggestedRole !== null,
      role: column.suggestedRole ?? fallbackRole(column.dataType),
      ecrName,
    };
  });
}

/** A column set problem: a row key and (if needed) a column. */
export interface ColumnProblem {
  readonly key:
    | 'piWizard.problem.none'
    | 'piWizard.problem.key'
    | 'piWizard.problem.single'
    | 'piWizard.problem.start'
    | 'piWizard.problem.duplicate'
    | 'piWizard.problem.name'
    | 'piWizard.problem.changedAtType';
  readonly column: string | null;
}

/** The same invariants as on the server (`SourceEntity.ConfigureColumns`); an empty list — can proceed. */
export function columnProblems(picked: Pick<PickedObject, 'method' | 'kind'>, columns: readonly WizardColumn[]): ColumnProblem[] {
  const chosen = columns.filter((column) => column.selected);
  if (chosen.length === 0) return [{ key: 'piWizard.problem.none', column: null }];

  const problems: ColumnProblem[] = [];
  const names = new Set<string>();
  for (const column of chosen) {
    const ecr = column.ecrName.trim();
    if (ecr.length === 0 || ecr.length > 128 || /\p{Cc}/u.test(ecr)) {
      problems.push({ key: 'piWizard.problem.name', column: column.name });
    } else if (names.has(ecr.toLowerCase())) {
      problems.push({ key: 'piWizard.problem.duplicate', column: ecr });
    }
    names.add(ecr.toLowerCase());
    if (hasRole(column, 'ChangedAt') && column.dataType !== null && !DateType.test(column.dataType)) {
      problems.push({ key: 'piWizard.problem.changedAtType', column: column.name });
    }
  }

  if (chosen.filter((column) => hasRole(column, 'Key')).length !== 1) problems.push({ key: 'piWizard.problem.key', column: null });
  for (const role of ['Start', 'End', 'ChangedAt'] as const) {
    if (chosen.filter((column) => column.role === role).length > 1) {
      problems.push({ key: 'piWizard.problem.single', column: role });
      break;
    }
  }
  if (needsStart(picked) && !chosen.some((column) => hasRole(column, 'Start'))) {
    problems.push({ key: 'piWizard.problem.start', column: null });
  }

  return problems;
}

/** Problem text (each `t()` is a literal: the key guard sees them in the text). */
export function problemText(problem: ColumnProblem): string {
  const column = problem.column ?? '';
  switch (problem.key) {
    case 'piWizard.problem.none':
      return t('piWizard.problem.none');
    case 'piWizard.problem.key':
      return t('piWizard.problem.key');
    case 'piWizard.problem.single':
      return t('piWizard.problem.single', { role: roleLabel(column as ColumnRole) });
    case 'piWizard.problem.start':
      return t('piWizard.problem.start');
    case 'piWizard.problem.duplicate':
      return t('piWizard.problem.duplicate', { name: column });
    case 'piWizard.problem.name':
      return t('piWizard.problem.name', { column });
    case 'piWizard.problem.changedAtType':
      return t('piWizard.problem.changedAtType', { column });
  }
}

/** Body of `PUT sources/{id}/columns`. */
export function columnsBody(picked: PickedObject, columns: readonly WizardColumn[]): SetSourceEntityColumnsBody {
  return {
    readMethod: picked.method,
    sql: picked.method === 'Sql' ? picked.sql : null,
    columns: columns
      .filter((column) => column.selected)
      .map((column) => ({
        columnName: column.name,
        role: column.role,
        ecrName: column.ecrName.trim(),
        dataType: column.dataType,
      })),
  };
}

/** The column with a role (first), or `null`. */
/**
 * The role of a source COLUMN (Key, Start, Value…) is not a user role: the client makes no access decisions (FR-14.10).
 */
export function hasRole(column: Pick<WizardColumn, 'role'>, role: ColumnRole): boolean {
  return column.role === role;
}

export function columnWithRole(columns: readonly WizardColumn[], role: ColumnRole): WizardColumn | null {
  return columns.find((column) => column.selected && column.role === role) ?? null;
}

/** Role label (`t()` literals). */
export function roleLabel(role: ColumnRole): string {
  switch (role) {
    case 'Key':
      return t('piWizard.role.Key');
    case 'Start':
      return t('piWizard.role.Start');
    case 'End':
      return t('piWizard.role.End');
    case 'ChangedAt':
      return t('piWizard.role.ChangedAt');
    case 'Dimension':
      return t('piWizard.role.Dimension');
    case 'Value':
      return t('piWizard.role.Value');
    case 'Text':
      return t('piWizard.role.Text');
  }
}

const IsoDateTime = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;

/** Preview cell value for a person: a date — local, `null` — a dash, a long GUID — shortened with the full one in the hint. */
export function cellText(value: unknown): string {
  if (value === null || value === undefined) return '—';
  if (typeof value === 'string') {
    if (IsoDateTime.test(value)) {
      const date = new Date(value);
      if (!Number.isNaN(date.getTime())) return formatDateTime(date, { dateStyle: 'short', timeStyle: 'medium' });
    }

    return value;
  }
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);

  return JSON.stringify(value);
}

/** Sample values: the first non-empty one in each preview column. */
export function examplesOf(
  columns: readonly { readonly name: string }[],
  rows: readonly (readonly unknown[])[],
): Map<string, string | null> {
  const result = new Map<string, string | null>();
  columns.forEach((column, index) => {
    const row = rows.find((candidate) => candidate[index] !== null && candidate[index] !== undefined && candidate[index] !== '');
    result.set(column.name, row === undefined ? null : cellText(row[index]));
  });

  return result;
}
