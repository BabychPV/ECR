import { vi } from 'vitest';
import type { RegistryDefDto, RegistryDefinitionDto } from '@/api/types';
import type { RegistryBatchRequest, RegistryRow } from '../../rows/api';

/**
 * The master-detail editor server for tests (`FR-8.16`): stream cases (`STREAM_CASE`) with gas
 * composition (`GAS_COMPOSITION`, a case part) and components (`COMPONENT`, a plain composition reference).
 */

type Field = RegistryDefinitionDto['fields'][number];

function field(id: number, code: string, dataType: string, lookupRegistryDefId: number | null = null): Field {
  return {
    id,
    code,
    nameL10n: { values: { en: code } },
    dataType,
    isRequired: false,
    isScopeField: false,
    lookupRegistryDefId,
    unitId: null,
  };
}

const Cases: RegistryDefinitionDto = {
  id: 2,
  code: 'STREAM_CASE',
  nameL10n: { values: { en: 'Stream cases' } },
  isTemporal: false,
  sourceKind: 'Local',
  definitionVersion: 1,
  dataRevision: 1,
  codeMode: 'Auto',
  fields: [field(21, 'CASE_NAME', 'String')],
  relations: [],
  rules: [
    {
      id: 1,
      code: 'SUM_100',
      expression: '…',
      isActive: true,
      messageL10n: { values: {} },
      parametersJson: '{"template":"childSum","child":"GAS_COMPOSITION","field":"MOL_PCT","target":100,"tolerance":0.5}',
      ruleKind: 'Expression',
      severity: 'Warning',
    },
  ],
  mappings: [],
};

const Composition: RegistryDefinitionDto = {
  ...Cases,
  id: 3,
  code: 'GAS_COMPOSITION',
  nameL10n: { values: { en: 'Gas composition' } },
  fields: [field(31, 'CASE', 'Lookup', 2), field(32, 'COMPONENT', 'Lookup', 4), field(33, 'MOL_PCT', 'Decimal')],
  relations: [
    { kind: 'Composition', fieldCode: 'CASE', targetRegistryDefId: 2, targetRegistryCode: 'STREAM_CASE', linkKind: null, linkCount: null, onParentDelete: 'Cascade' },
    { kind: 'Cascade', fieldCode: 'COMPONENT', targetRegistryDefId: 4, targetRegistryCode: 'COMPONENT', linkKind: null, linkCount: null },
  ],
  rules: [],
};

const Component: RegistryDefinitionDto = { ...Cases, id: 4, code: 'COMPONENT', fields: [], rules: [] };

/**
 * The third level from the top (`STREAM → STREAM_CASE → GAS_COMPOSITION`, exactly the chain that
 * `FR-8.16` describes): cases become a part of the stream.
 */
const Streams: RegistryDefinitionDto = { ...Cases, id: 1, code: 'STREAM', nameL10n: { values: { en: 'Streams' } }, fields: [], rules: [] };

const CasesOfStream: RegistryDefinitionDto = {
  ...Cases,
  fields: [field(20, 'STREAM', 'Lookup', 1), ...Cases.fields],
  relations: [
    { kind: 'Composition', fieldCode: 'STREAM', targetRegistryDefId: 1, targetRegistryCode: 'STREAM', linkKind: null, linkCount: null, onParentDelete: 'Cascade' },
  ],
};

function listed(definition: RegistryDefinitionDto): RegistryDefDto {
  return {
    id: definition.id,
    code: definition.code,
    nameL10n: definition.nameL10n,
    fields: definition.fields,
    isHierarchical: false,
    isTemporal: false,
    sourceKind: 'Local',
  };
}

function row(id: number, code: string, values: Record<string, string>, display = code): RegistryRow {
  return {
    id,
    code,
    display,
    parentEntryId: null,
    validFrom: null,
    validTo: null,
    version: `v${id}`,
    values: Object.fromEntries(Object.entries(values).map(([key, value]) => [key, { value, display: null, unit: null }])),
  };
}

const CaseRows = [row(77, 'E77', { CASE_NAME: '370 Summer' }, '370 Summer'), row(78, 'E78', { CASE_NAME: '370 Winter' }, '370 Winter')];
// ⚠ A case name repeats between streams (PK — `(STREAM, CASE_NAME)`): "370 Winter" is in S2 too.
const StreamCaseRows = [
  row(77, 'E77', { STREAM: '11', CASE_NAME: '370 Summer' }, '370 Summer'),
  row(78, 'E78', { STREAM: '11', CASE_NAME: '370 Winter' }, '370 Winter'),
  row(79, 'E79', { STREAM: '12', CASE_NAME: '370 Winter' }, '370 Winter'),
];
const StreamRows = [row(11, 'S1', {}, 'Stream 1'), row(12, 'S2', {}, 'Stream 2')];
export const PartRows = [row(501, 'E501', { CASE: '77', COMPONENT: '3', MOL_PCT: '60' }), row(502, 'E502', { CASE: '77', COMPONENT: '5', MOL_PCT: '39.8' })];
const ComponentRows = [row(3, 'N2', {}, 'Nitrogen'), row(5, 'CH4', {}, 'Methane'), row(6, 'C2H6', {}, 'Ethane')];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

function page(items: RegistryRow[]): unknown {
  return { items, nextCursor: null, totalCount: items.length };
}

export interface Server {
  readonly batches: { code: string; dryRun: string | null; body: RegistryBatchRequest }[];
  readonly rowQueries: string[];
  /** What was asked of `value-readers`: `CODE?field=…`. */
  readonly readersAsked: string[];
}

/** Stand variants. */
export interface ServerOptions {
  /** Three levels: `STREAM → STREAM_CASE → GAS_COMPOSITION`. */
  readonly threeLevels?: boolean;
  /** A save (not `dryRun`) answers only after this promise — "request in flight". */
  readonly holdCommit?: Promise<unknown>;
  /**
   * Top panel cases — in two pages: the first with `nextCursor`, the second — `E999`. The first page
   * is deliberately small: the point of the check is page stitching and the edit staying unchanged, not volume; 100 rows of
   * Mantine fields in jsdom render in ~2 s and on one core hit the 5-second `asyncUtilTimeout`.
   */
  readonly pagedCases?: boolean;
  /** A "through the user's eyes" simulation session (`/me.isSimulation`). */
  readonly simulation?: boolean;
  /** The report of a batch instead of "everything passed" (F445). */
  readonly batch?: (body: RegistryBatchRequest) => unknown;
  /** The registry of the parts is archived (F445). */
  readonly partsArchived?: boolean;
  /** Parts stored now instead of the ones at the opening (F445). */
  readonly partsNow?: () => typeof PartRows;
  /** How many formulas and scripts read the changed values (F246). */
  readonly readers?: number;
}

export function mockServer(permissions: string[], options: ServerOptions = {}): Server {
  const server: Server = { batches: [], rowQueries: [], readersAsked: [] };
  const definitions: Record<string, RegistryDefinitionDto> = options.threeLevels === true
    ? { STREAM: Streams, STREAM_CASE: CasesOfStream, GAS_COMPOSITION: Composition, COMPONENT: Component }
    : { STREAM_CASE: Cases, GAS_COMPOSITION: Composition, COMPONENT: Component };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');
      const path = url.pathname;

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: {} });

      if (path.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: options.simulation === true,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 9,
          userName: 'tester',
        });
      }

      if (path.endsWith('/api/v1/registries')) return json(Object.values(definitions).map(listed));

      const match = /\/api\/v1\/registries\/([^/]+)\/(definition|rows|entries\/batch|value-readers)$/.exec(path);
      const code = decodeURIComponent(match?.[1] ?? '');

      if (match?.[2] === 'value-readers') {
        server.readersAsked.push(`${code}?${url.searchParams.toString()}`);
        return json({ total: options.readers ?? 0, mayRead: 0, namesShown: false, items: [] });
      }

      if (match?.[2] === 'definition') {
        return json({ ...definitions[code], isArchived: options.partsArchived === true && code === 'GAS_COMPOSITION' });
      }

      if (match?.[2] === 'rows') {
        server.rowQueries.push(`${code}?${url.searchParams.toString()}`);
        const parent = url.searchParams.get('parentEntryId');
        if (code === 'STREAM') return json(page(StreamRows));
        if (code === 'STREAM_CASE') {
          if (options.pagedCases === true) {
            if (url.searchParams.get('cursor') === 'c2') {
              return json({ items: [row(999, 'E999', { CASE_NAME: 'Late' }, 'Late')], nextCursor: null, totalCount: 101 });
            }
            const first = [...CaseRows, ...Array.from({ length: 3 }, (_, i) => row(1000 + i, `F${String(i)}`, { CASE_NAME: `F${String(i)}` }))];
            return json({ items: first, nextCursor: 'c2', totalCount: 101 });
          }
          return json(page(options.threeLevels === true ? StreamCaseRows.filter((item) => item.values['STREAM']?.value === parent) : CaseRows));
        }
        if (code === 'COMPONENT') return json(page(ComponentRows));
        const ids = url.searchParams.getAll('id');
        return json(
          page((options.partsNow?.() ?? PartRows).filter((part) => (ids.length > 0 ? ids.includes(String(part.id)) : part.values['CASE']?.value === parent))),
        );
      }

      if (match?.[2] === 'entries/batch') {
        const body = JSON.parse(String(init?.body)) as RegistryBatchRequest;
        server.batches.push({ code, dryRun: url.searchParams.get('dryRun'), body });
        if (url.searchParams.get('dryRun') === 'false' && options.holdCommit !== undefined) await options.holdCommit;
        const report = options.batch?.(body);
        if (report !== undefined) return json(report);
        return json({
          added: 1,
          applied: url.searchParams.get('dryRun') === 'false',
          deleted: 0,
          dryRun: url.searchParams.get('dryRun') === 'true',
          unchanged: 0,
          updated: 1,
          rows: body.items.map((item) => ({ clientRowId: item.clientRowId, entryId: item.id, status: 'updated', version: null, errors: [] })),
          rules: [],
        });
      }

      return json(null);
    }),
  );

  return server;
}

