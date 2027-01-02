import type { components } from '@/api/schema';

/** Dataset description — the same value the draft stores and the `ecr-report-dataset.json` file carries. */
export type DatasetSpec = components['schemas']['ReportDatasetSpec'];
export type DatasetColumnSpec = components['schemas']['DatasetColumnSpec'];
export type DatasetSourceSpec = components['schemas']['DatasetSourceSpec'];
export type DatasetMapSpec = components['schemas']['DatasetMapSpec'];
export type DatasetColumnKind = components['schemas']['ReportDatasetColumnKind'];
export type DatasetSourceShape = components['schemas']['ReportDatasetSourceShape'];
export type DatasetSourceSchema = components['schemas']['DatasetSourceSchema'];
export type DatasetSourceColumn = components['schemas']['DatasetSourceColumn'];
export type DatasetMapProposal = components['schemas']['DatasetMapProposal'];
export type DatasetJoinSpec = components['schemas']['DatasetJoinSpec'];
/** What a source starts from when it is not a table of a document (F399), and the answers about its rows. */
export type DatasetBase = components['schemas']['DatasetBaseSpec'];
export type DatasetJoinKind = components['schemas']['ReportDatasetJoinKind'];

/** The description format version the editor writes. */
export const DATASET_SPEC_SCHEMA = 1;

/**
 * Where the source reads from: a template table or — for the `CalcSubject` form («External calculation», integ-calc-pi-3) — the view
 * of the calculation flow `rpt.cs_<Code>`; then the template, sheet and table codes are empty, and the flow is `calcSubjectCode`.
 */
export interface SourceRef {
  templateCode: string;
  sheetCode: string;
  tableCode: string;
  shape: DatasetSourceShape;
  calcSubjectCode?: string | null;
}

/** The calculation flow for the «External calculation» source. */
export type DatasetCalcSubject = components['schemas']['DatasetCalcSubject'];

/** Alias of the permit header join that the editor adds to an «External calculation» source with a permit type. */
export const CALC_PERMIT_JOIN_ALIAS = 'permit';

/** Whether the source reads a calculation flow, not a template table. */
export function isCalcSubjectSource(source: Pick<DatasetSourceSpec, 'shape'>): boolean {
  return source.shape === 'CalcSubject';
}

/** Reference to a description source (for view columns and auto-mapping). */
export function sourceRefOf(source: DatasetSourceSpec): SourceRef {
  return isCalcSubjectSource(source)
    ? { templateCode: '', sheetCode: '', tableCode: '', shape: 'CalcSubject', calcSubjectCode: source.calcSubjectCode ?? '' }
    : { templateCode: source.templateCode, sheetCode: source.sheetCode, tableCode: source.tableCode, shape: source.shape };
}

/** Reference to a calculation flow as a source. */
export function calcSubjectRef(code: string): SourceRef {
  return { templateCode: '', sheetCode: '', tableCode: '', shape: 'CalcSubject', calcSubjectCode: code };
}

/** A matrix cell: dataset column × source. `source` — the source number from 1, as in check remarks. */
export interface CellRef {
  column: string;
  source: number;
}

/** Timeline remark: the successor source overlaps the predecessor, has a gap with it or the bound is not closed. */
export interface TimelineIssue {
  kind: 'overlap' | 'gap' | 'open';
  /** Successor source number (from 1). */
  source: number;
  /** Predecessor number (from 1). */
  previous: number;
}

/** Difference of the view contract between the active revision and the draft — what the report author will see. */
export interface ContractDiff {
  added: string[];
  removed: string[];
  retyped: { code: string; from: DatasetColumnKind; to: DatasetColumnKind }[];
  reordered: boolean;
  sourcesBefore: number;
  sourcesAfter: number;
}

const CODE_PATTERN = /^[A-Za-z][A-Za-z0-9_]{0,99}$/;

/** A dataset or column code: a Latin letter, then letters, digits and «_». Service names with «_» at the start are not for columns. */
export function isValidCode(code: string): boolean {
  return CODE_PATTERN.test(code);
}

/** An empty description: columns and sources are added in the editor. */
export function emptySpec(code: string, name: Record<string, string>, consumer: string | null = null): DatasetSpec {
  return { schema: DATASET_SPEC_SCHEMA, code, name, description: null, consumer, columns: [], sources: [] };
}

/**
 * A source without bounds and mappings. For a calculation flow with a permit type (`permitTypeCode`) — immediately with the permit header
 * join by the flow row's `_PermitId` (`permit`): the author takes the permit columns from it, and it gets into the view only then.
 */
export function newSource(ref: SourceRef, permitTypeCode: string | null = null): DatasetSourceSpec {
  const calc = ref.shape === 'CalcSubject';
  return {
    templateCode: calc ? '' : ref.templateCode,
    sheetCode: calc ? '' : ref.sheetCode,
    tableCode: calc ? '' : ref.tableCode,
    shape: ref.shape,
    ...(calc ? { calcSubjectCode: ref.calcSubjectCode ?? '' } : {}),
    label: null,
    fromYearMonth: null,
    toYearMonth: null,
    succeeds: null,
    templateVersions: null,
    rowFilter: null,
    joins:
      calc && permitTypeCode !== null && permitTypeCode.length > 0
        ? [
            {
              alias: CALC_PERMIT_JOIN_ALIAS,
              kind: 'PermitHeader',
              target: { permitType: permitTypeCode, table: null, registry: null, sheet: null },
              keys: [{ source: '_PermitId', target: '_EntryId', from: null, asOf: null }],
            },
          ]
        : null,
    map: {},
  };
}

/** Whether the source starts from a permit, its table or a registry: it has no document, so neither months nor a predecessor. */
export function isBaseShape(shape: DatasetSourceShape): boolean {
  return shape === 'Permit' || shape === 'PermitTable' || shape === 'Registry' || shape === 'GasComposition';
}

/** A source that starts from a permit, its table or a registry; only the codes of its own shape are kept, without spaces around them. */
export function newBaseSource(shape: DatasetSourceShape, base: DatasetBase): DatasetSourceSpec {
  const code = (text: string | null | undefined): string | null => (text ?? '').trim() || null;
  return {
    ...newSource({ templateCode: '', sheetCode: '', tableCode: '', shape }),
    base: {
      ...base,
      permitType: shape === 'Permit' || shape === 'PermitTable' ? code(base.permitType) : null,
      table: shape === 'PermitTable' ? code(base.table) : null,
      registry: shape === 'Registry' ? code(base.registry) : null,
      gasLevel: shape === 'GasComposition' ? (base.gasLevel ?? null) : null,
    },
  };
}

/** Columns of the data set that have a column of the same name in the source. */
export function sameNameProposals(spec: DatasetSpec, schema: DatasetSourceSchema): DatasetMapProposal[] {
  const names = new Map(dataColumns(schema).map((column) => [column.name.toLowerCase(), column.name]));
  return spec.columns.map((column) => ({
    columnCode: column.code,
    sourceColumn: names.get(column.code.toLowerCase()) ?? null,
    confidence: 'Exact',
  }));
}

/** Project columns of the calculation flow view (`rpt.cs_<Code>`): service, though without «_» (in the dataset — `_ProjectId` / `_ProjectCode`). */
const CALC_PROJECT_COLUMNS: readonly string[] = ['ProjectId', 'ProjectCode'];

/** Source view columns that become dataset columns: without service ones (`_…`, in a flow also `ProjectId` and `ProjectCode`) and accompanying ones. */
export function dataColumns(schema: DatasetSourceSchema, shape: DatasetSourceShape = 'Wide'): DatasetSourceColumn[] {
  return schema.columns.filter(
    (column) =>
      !column.isService &&
      !column.isCompanion &&
      isValidCode(column.name) &&
      !(shape === 'CalcSubject' && CALC_PROJECT_COLUMNS.includes(column.name)),
  );
}

/** A «one table» dataset: each table data column — a dataset column with the same code, mapped one to one. */
export function specFromTable(
  code: string,
  name: Record<string, string>,
  consumer: string | null,
  ref: SourceRef,
  schema: DatasetSourceSchema,
  permitTypeCode: string | null = null,
): DatasetSpec {
  return specFromSource(code, name, consumer, newSource(ref, permitTypeCode), schema);
}

/** The same for a source that is ready: every data column of its view becomes a column of the data set. */
export function specFromSource(
  code: string,
  name: Record<string, string>,
  consumer: string | null,
  source: DatasetSourceSpec,
  schema: DatasetSourceSchema,
): DatasetSpec {
  const columns = dataColumns(schema, source.shape);
  for (const column of columns) {
    source.map[column.name] = { kind: 'Column', column: column.name };
  }

  return {
    ...emptySpec(code, name, consumer),
    columns: columns.map((column) => ({ code: column.name, kind: column.kind })),
    sources: [source],
  };
}

function findKey(map: DatasetSourceSpec['map'], code: string): string | undefined {
  // Usually the key is written in the same case as the column code: then iterating all keys is not needed. The matrix asks
  // this for every cell on every render — on a dataset of two hundred columns the iteration gave tens of thousands of comparisons.
  if (Object.hasOwn(map, code)) {
    return code;
  }

  const wanted = code.toLowerCase();
  return Object.keys(map).find((key) => key.toLowerCase() === wanted);
}

/** Cell mapping; `undefined` — the cell is not filled. Column codes are compared case-insensitively, as on the server. */
export function mapOf(spec: DatasetSpec, cell: CellRef): DatasetMapSpec | undefined {
  const source = spec.sources[cell.source - 1];
  if (!source) {
    return undefined;
  }

  const key = findKey(source.map, cell.column);
  return key === undefined ? undefined : source.map[key];
}

/** Sets one mapping into several cells; `null` — clears them. */
export function setMap(spec: DatasetSpec, cells: readonly CellRef[], map: DatasetMapSpec | null): DatasetSpec {
  const sources = spec.sources.map((source, index) => {
    const mine = cells.filter((cell) => cell.source === index + 1);
    if (mine.length === 0) {
      return source;
    }

    const next = { ...source.map };
    for (const cell of mine) {
      const key = findKey(next, cell.column);
      if (key !== undefined) {
        delete next[key];
      }

      if (map !== null) {
        next[cell.column] = { ...map };
      }
    }

    return { ...source, map: next };
  });

  return { ...spec, sources };
}

/** Cells without a mapping: the dataset column will be empty for the rows of this source. */
export function unmappedCells(spec: DatasetSpec): CellRef[] {
  const result: CellRef[] = [];
  spec.sources.forEach((source, index) => {
    for (const column of spec.columns) {
      if (findKey(source.map, column.code) === undefined) {
        result.push({ column: column.code, source: index + 1 });
      }
    }
  });
  return result;
}

/** Whether the dataset has a column with this code (case-insensitive). */
export function hasColumn(spec: DatasetSpec, code: string): boolean {
  const wanted = code.toLowerCase();
  return spec.columns.some((column) => column.code.toLowerCase() === wanted);
}

/** Appends a column; does not duplicate a column with an existing code. */
export function addColumn(spec: DatasetSpec, column: DatasetColumnSpec): DatasetSpec {
  return hasColumn(spec, column.code) ? spec : { ...spec, columns: [...spec.columns, column] };
}

/** Changes a column; a code change carries its mappings over in all sources. */
export function updateColumn(spec: DatasetSpec, code: string, patch: Partial<DatasetColumnSpec>): DatasetSpec {
  const current = spec.columns.find((column) => column.code === code);
  if (!current) {
    return spec;
  }

  const nextCode = patch.code ?? code;
  if (nextCode !== code && spec.columns.some((column) => column !== current && column.code.toLowerCase() === nextCode.toLowerCase())) {
    return spec;
  }

  const columns = spec.columns.map((column) => (column === current ? { ...column, ...patch } : column));
  if (nextCode === code) {
    return { ...spec, columns };
  }

  const sources = spec.sources.map((source) => {
    const key = findKey(source.map, code);
    if (key === undefined) {
      return source;
    }

    const { [key]: moved, ...rest } = source.map;
    return moved === undefined ? source : { ...source, map: { ...rest, [nextCode]: moved } };
  });
  return { ...spec, columns, sources };
}

/** Removes a column together with its mappings. */
export function removeColumn(spec: DatasetSpec, code: string): DatasetSpec {
  const sources = spec.sources.map((source) => {
    const key = findKey(source.map, code);
    if (key === undefined) {
      return source;
    }

    const { [key]: _dropped, ...rest } = source.map;
    return { ...source, map: rest };
  });
  return { ...spec, columns: spec.columns.filter((column) => column.code !== code), sources };
}

/**
 * Removes several columns together with their mappings in one pass (not N times via `removeColumn`: at 500+
 * columns that is N copies of all mapping maps). Codes are compared case-insensitively, as everywhere in the description.
 */
export function removeColumns(spec: DatasetSpec, codes: Iterable<string>): DatasetSpec {
  const drop = new Set<string>();
  for (const code of codes) {
    drop.add(code.toLowerCase());
  }

  if (!spec.columns.some((column) => drop.has(column.code.toLowerCase()))) {
    return spec;
  }

  const sources = spec.sources.map((source) => {
    const keys = Object.keys(source.map);
    if (!keys.some((key) => drop.has(key.toLowerCase()))) {
      return source;
    }

    const map: DatasetSourceSpec['map'] = {};
    for (const key of keys) {
      const item = source.map[key];
      if (item !== undefined && !drop.has(key.toLowerCase())) {
        map[key] = item;
      }
    }

    return { ...source, map };
  });
  return { ...spec, columns: spec.columns.filter((column) => !drop.has(column.code.toLowerCase())), sources };
}

/** Where to move the selected columns: by one place or to the edge of the list. */
export type ColumnShift = 'up' | 'down' | 'start' | 'end';

/**
 * Moves the selected columns together, keeping their mutual order. «Up/down» — by one place (a block already against
 * the edge stays), «to start/to end» — compresses the selection to the edge of the list.
 */
export function moveColumns(spec: DatasetSpec, codes: Iterable<string>, shift: ColumnShift): DatasetSpec {
  const picked = new Set<string>();
  for (const code of codes) {
    picked.add(code.toLowerCase());
  }

  const isPicked = (column: DatasetColumnSpec): boolean => picked.has(column.code.toLowerCase());
  const before = spec.columns;
  let columns: DatasetColumnSpec[];
  if (shift === 'start' || shift === 'end') {
    const chosen = before.filter(isPicked);
    const rest = before.filter((column) => !isPicked(column));
    columns = shift === 'start' ? [...chosen, ...rest] : [...rest, ...chosen];
  } else {
    columns = [...before];
    if (shift === 'up') {
      for (let at = 1; at < columns.length; at += 1) {
        const current = columns[at];
        const previous = columns[at - 1];
        if (current !== undefined && previous !== undefined && isPicked(current) && !isPicked(previous)) {
          columns[at - 1] = current;
          columns[at] = previous;
        }
      }
    } else {
      for (let at = columns.length - 2; at >= 0; at -= 1) {
        const current = columns[at];
        const next = columns[at + 1];
        if (current !== undefined && next !== undefined && isPicked(current) && !isPicked(next)) {
          columns[at + 1] = current;
          columns[at] = next;
        }
      }
    }
  }

  return columns.every((column, at) => column === before[at]) ? spec : { ...spec, columns };
}

/** Moves a column to position `toIndex` (the column order is the order in the view). */
export function moveColumn(spec: DatasetSpec, code: string, toIndex: number): DatasetSpec {
  const from = spec.columns.findIndex((column) => column.code === code);
  if (from < 0) {
    return spec;
  }

  const target = Math.max(0, Math.min(spec.columns.length - 1, toIndex));
  if (target === from) {
    return spec;
  }

  const columns = [...spec.columns];
  const [moved] = columns.splice(from, 1);
  if (moved === undefined) {
    return spec;
  }

  columns.splice(target, 0, moved);
  return { ...spec, columns };
}

/**
 * Appends a source. Auto-mapping suggestions become mappings only for columns for which the server found a pair;
 * the other cells stay unfilled — they are visible in the matrix.
 */
export function addSource(spec: DatasetSpec, source: DatasetSourceSpec, proposals: readonly DatasetMapProposal[] = []): DatasetSpec {
  const map = { ...source.map };
  for (const proposal of proposals) {
    if (proposal.sourceColumn !== null && hasColumn(spec, proposal.columnCode) && findKey(map, proposal.columnCode) === undefined) {
      map[proposal.columnCode] = { kind: 'Column', column: proposal.sourceColumn };
    }
  }

  return { ...spec, sources: [...spec.sources, { ...source, map }] };
}

/** Changes source properties (bounds, label, succession). */
export function updateSource(spec: DatasetSpec, ordinal: number, patch: Partial<DatasetSourceSpec>): DatasetSpec {
  return { ...spec, sources: spec.sources.map((source, index) => (index + 1 === ordinal ? { ...source, ...patch } : source)) };
}

/** Removes a source; «continues source N» references in other sources are shifted or cleared. */
export function removeSource(spec: DatasetSpec, ordinal: number): DatasetSpec {
  const sources = spec.sources
    .filter((_, index) => index + 1 !== ordinal)
    .map((source) => {
      if (source.succeeds === null || source.succeeds === undefined) {
        return source;
      }

      if (source.succeeds === ordinal) {
        return { ...source, succeeds: null };
      }

      return source.succeeds > ordinal ? { ...source, succeeds: source.succeeds - 1 } : source;
    });
  return { ...spec, sources };
}

/** Whether a number looks like a month `yyyymm` (the same bounds the server accepts). */
export function isYearMonth(value: number): boolean {
  const month = value % 100;
  const year = Math.trunc(value / 100);
  return Number.isInteger(value) && year >= 1900 && year <= 2999 && month >= 1 && month <= 12;
}

/** The next month after `yyyymm`. */
export function nextYearMonth(value: number): number {
  return value % 100 === 12 ? (Math.trunc(value / 100) + 1) * 100 + 1 : value + 1;
}

/** The previous month before `yyyymm`. */
export function previousYearMonth(value: number): number {
  return value % 100 === 1 ? (Math.trunc(value / 100) - 1) * 100 + 12 : value - 1;
}

/** Sets a source bound; `null` — the bound is open. */
export function setBoundary(spec: DatasetSpec, ordinal: number, edge: 'from' | 'to', yearMonth: number | null): DatasetSpec {
  return updateSource(spec, ordinal, edge === 'from' ? { fromYearMonth: yearMonth } : { toYearMonth: yearMonth });
}

/**
 * Appends a successor source: the predecessor is closed by the month before `fromYearMonth`, the new source starts from it and
 * is marked as a successor — so the bounds neither overlap nor leave a gap.
 */
export function addSuccessor(
  spec: DatasetSpec,
  previous: number,
  source: DatasetSourceSpec,
  fromYearMonth: number,
  proposals: readonly DatasetMapProposal[] = [],
): DatasetSpec {
  const closed = setBoundary(spec, previous, 'to', previousYearMonth(fromYearMonth));
  return addSource(closed, { ...source, fromYearMonth, succeeds: previous }, proposals);
}

/** Timeline remarks — the same rule the server checks for successor sources. */
export function timelineIssues(spec: DatasetSpec): TimelineIssue[] {
  const result: TimelineIssue[] = [];
  spec.sources.forEach((next, index) => {
    const ordinal = index + 1;
    const previous = next.succeeds;
    if (previous === null || previous === undefined || previous < 1 || previous > spec.sources.length || previous === ordinal) {
      return;
    }

    const prev = spec.sources[previous - 1];
    if (!prev) {
      return;
    }

    if (prev.toYearMonth === null || next.fromYearMonth === null) {
      result.push({ kind: 'open', source: ordinal, previous });
      return;
    }

    const expected = nextYearMonth(prev.toYearMonth);
    if (next.fromYearMonth < expected) {
      result.push({ kind: 'overlap', source: ordinal, previous });
    } else if (next.fromYearMonth > expected) {
      result.push({ kind: 'gap', source: ordinal, previous });
    }
  });
  return result;
}

/** What will change for the report author after publishing the draft. Without an active revision all columns are new. */
/** Whether two descriptions say the same: the order of keys and empty optional fields do not matter. */
export function sameSpec(a: DatasetSpec, b: DatasetSpec): boolean {
  return canonical(a) === canonical(b);
}

function canonical(value: unknown): string {
  return JSON.stringify(value, (_, part: unknown) =>
    part === null
      ? undefined
      : typeof part === 'object' && !Array.isArray(part)
        ? Object.fromEntries(Object.entries(part as Record<string, unknown>).filter(([, v]) => v !== null).sort(([x], [y]) => (x < y ? -1 : 1)))
        : part,
  );
}

export function contractDiff(published: DatasetSpec | null, draft: DatasetSpec): ContractDiff {
  const before = new Map((published?.columns ?? []).map((column) => [column.code.toLowerCase(), column]));
  const after = new Map(draft.columns.map((column) => [column.code.toLowerCase(), column]));

  const added = draft.columns.filter((column) => !before.has(column.code.toLowerCase())).map((column) => column.code);
  const removed = (published?.columns ?? []).filter((column) => !after.has(column.code.toLowerCase())).map((column) => column.code);
  const retyped = draft.columns.flatMap((column) => {
    const old = before.get(column.code.toLowerCase());
    return old && old.kind !== column.kind ? [{ code: column.code, from: old.kind, to: column.kind }] : [];
  });

  const keptBefore = (published?.columns ?? []).filter((column) => after.has(column.code.toLowerCase())).map((column) => column.code.toLowerCase());
  const keptAfter = draft.columns.filter((column) => before.has(column.code.toLowerCase())).map((column) => column.code.toLowerCase());

  return {
    added,
    removed,
    retyped,
    reordered: keptBefore.join('|') !== keptAfter.join('|'),
    sourcesBefore: published?.sources.length ?? 0,
    sourcesAfter: draft.sources.length,
  };
}

/** A short mapping label for a matrix cell. */
export function mapText(map: DatasetMapSpec | undefined): string {
  if (!map) {
    return '';
  }

  const prefix = map.join ? `${map.join}.` : '';
  switch (map.kind) {
    case 'Column':
      return `${prefix}${map.column ?? ''}`;
    case 'FirstNonEmpty':
      return (map.columns ?? []).map((column) => `${prefix}${column}`).join(' ▸ ');
    case 'Constant':
      return `= ${map.value ?? ''}`;
    case 'Service':
      return `@${map.service ?? ''}`;
    default:
      return '∅';
  }
}

/** Parses a description file: a JSON object is required; the rest is checked by the server with the same rules as the draft. */
export function parseSpecText(text: string): DatasetSpec | null {
  try {
    const value: unknown = JSON.parse(text);
    return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as DatasetSpec) : null;
  } catch {
    return null;
  }
}

/** Alias of the built-in document header join: present in every source without description, not managed as an own join. */
export const HEADER_JOIN_ALIAS = 'header';

/** The maximum joins per source (the same ceiling as on the server). */
export const MAX_JOINS_PER_SOURCE = 6;

const ALIAS_PATTERN = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/** Join alias: a Latin letter, then letters, digits and «_», up to 64; `header` is reserved. */
export function isValidJoinAlias(alias: string): boolean {
  return ALIAS_PATTERN.test(alias) && alias.toLowerCase() !== HEADER_JOIN_ALIAS;
}

/** Source joins (an empty list if there are none). */
export function joinsOf(spec: DatasetSpec, ordinal: number): DatasetJoinSpec[] {
  return spec.sources[ordinal - 1]?.joins ?? [];
}

/** A free alias for a new join: `join1`, `join2`… */
export function nextJoinAlias(joins: readonly DatasetJoinSpec[]): string {
  const taken = new Set(joins.map((join) => join.alias.toLowerCase()));
  let n = joins.length + 1;
  while (taken.has(`join${String(n)}`)) {
    n += 1;
  }

  return `join${String(n)}`;
}

/** Appends a join; beyond the ceiling — no change. */
export function addJoin(spec: DatasetSpec, ordinal: number, join: DatasetJoinSpec): DatasetSpec {
  const joins = joinsOf(spec, ordinal);
  return joins.length >= MAX_JOINS_PER_SOURCE ? spec : updateSource(spec, ordinal, { joins: [...joins, join] });
}

function retargetMaps(source: DatasetSourceSpec, alias: string, next: string | null): DatasetSourceSpec['map'] {
  const map: DatasetSourceSpec['map'] = {};
  for (const [code, item] of Object.entries(source.map)) {
    if (item.join !== alias) {
      map[code] = item;
    } else if (next !== null) {
      map[code] = { ...item, join: next };
    }
  }

  return map;
}

/**
 * Changes a join by position in the list. An alias change carries over to it the mappings that took columns from this
 * join; a kind or target change resets the keys — columns of another view are different.
 */
export function updateJoin(spec: DatasetSpec, ordinal: number, index: number, patch: Partial<DatasetJoinSpec>): DatasetSpec {
  const source = spec.sources[ordinal - 1];
  const current = source?.joins?.[index];
  if (!source || !current) {
    return spec;
  }

  const next = { ...current, ...patch };
  const joins = (source.joins ?? []).map((join, at) => (at === index ? next : join));
  const map = next.alias === current.alias ? source.map : retargetMaps(source, current.alias, next.alias);
  return updateSource(spec, ordinal, { joins, map });
}

/** Removes a join together with the mappings that took columns from it (those cells become unfilled). */
export function removeJoin(spec: DatasetSpec, ordinal: number, index: number): DatasetSpec {
  const source = spec.sources[ordinal - 1];
  const current = source?.joins?.[index];
  if (!source || !current) {
    return spec;
  }

  const joins = (source.joins ?? []).filter((_, at) => at !== index);
  return updateSource(spec, ordinal, { joins: joins.length === 0 ? null : joins, map: retargetMaps(source, current.alias, null) });
}

/** How many source cells take columns from this join. */
export function joinUsage(spec: DatasetSpec, ordinal: number, alias: string): number {
  const source = spec.sources[ordinal - 1];
  return source ? Object.values(source.map).filter((item) => item.join === alias).length : 0;
}

/**
 * Data columns of the source view that this source does not read yet: no source cell (a column or «first non-empty»,
 * without a join) references them. They appear when the template table grows with a new version.
 */
export function unreadSourceColumns(spec: DatasetSpec, ordinal: number, schema: DatasetSourceSchema): DatasetSourceColumn[] {
  const source = spec.sources[ordinal - 1];
  if (!source) {
    return [];
  }

  const read = new Set<string>();
  for (const map of Object.values(source.map)) {
    if (map.join !== null && map.join !== undefined && map.join.length > 0) {
      continue;
    }

    for (const name of [map.column, ...(map.columns ?? [])]) {
      if (name !== null && name !== undefined) {
        read.add(name.toLowerCase());
      }
    }
  }

  return dataColumns(schema).filter((column) => !read.has(column.name.toLowerCase()));
}

/**
 * Adds to the dataset all unread source columns: a new dataset column with the same code and kind, mapped to this
 * source one to one. If a column with such a code already exists in the dataset, only the empty cell of this source is filled —
 * an existing mapping is not overwritten. Cells of other sources stay unfilled and visible in the matrix.
 */
export function addUnreadColumns(spec: DatasetSpec, ordinal: number, schema: DatasetSourceSchema): DatasetSpec {
  let next = spec;
  for (const column of unreadSourceColumns(spec, ordinal, schema)) {
    const existing = next.columns.find((item) => item.code.toLowerCase() === column.name.toLowerCase());
    const code = existing?.code ?? column.name;
    if (existing === undefined) {
      next = addColumn(next, { code, kind: column.kind });
    } else if (mapOf(next, { column: code, source: ordinal }) !== undefined) {
      continue;
    }

    next = setMap(next, [{ column: code, source: ordinal }], { kind: 'Column', column: column.name });
  }

  return next;
}
