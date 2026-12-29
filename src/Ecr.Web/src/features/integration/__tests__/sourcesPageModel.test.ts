import { describe, expect, it } from 'vitest';
import type { SourceEntityStatus } from '@/api/types';
import type { DataSource } from '../dataSourceApi';
import type { CollectionSchedule } from '../scheduleApi';
import {
  filterReads,
  gapReadFrom,
  inState,
  isDraft,
  navConnections,
  needsAttention,
  problemsFirst,
  ReadStates,
  writesTo,
  type ReadListContext,
} from '../sourcesPage/model';
import { connectionOf, impliedTab } from '../sourcesPage/place';

/** The rules of the Sources page (F294) without the page. */

const Ok = { errorMessage: null, finishedAt: '2026-12-28T06:00:00Z', pointsRetrieved: 5, status: 'Succeeded' };
const entity = (id: number, over: Record<string, unknown> = {}): SourceEntityStatus =>
  ({
    code: `E${String(id)}`,
    dataSourceCode: 'PI_A',
    dataSourceId: 1,
    displayName: `Name ${String(id)}`,
    gapOverDays: null,
    id,
    isActive: true,
    lastRun: Ok,
    oldestGap: null,
    registryDefId: null,
    target: null,
    transport: 'PiSqlClient',
    ...over,
  }) as unknown as SourceEntityStatus;
const source = (id: number, code: string, over: Record<string, unknown> = {}): DataSource =>
  ({ id, code, nameL10n: { en: code }, isActive: true, transport: 'PiWebApi', credentialsState: 'Ok', ...over }) as unknown as DataSource;

const Calculation = { kind: 'Calculation', id: 4, code: 'FLARE_CALC', nameL10n: null, methodologyId: 9, methodologyCode: 'FLARE-1' };
const Registry = { kind: 'Registry', id: 3, code: 'Flares', nameL10n: { values: { en: 'Flare list' } }, methodologyId: null, methodologyCode: null };

describe('writesTo', () => {
  it('a calculation: its code, its methodology and links to both', () => {
    expect(writesTo(entity(1, { target: Calculation }))).toEqual({
      kind: 'Calculation',
      label: 'FLARE_CALC',
      methodology: 'FLARE-1',
      href: '/admin/external-calculations?panel=subject-4',
      methodologyHref: '/admin/methodologies/9/versions',
    });
  });

  it('a registry: its name, or its code when it has none', () => {
    expect(writesTo(entity(1, { target: Registry }))).toMatchObject({ kind: 'Registry', label: 'Flare list', href: '/admin/registries?code=Flares' });
    expect(writesTo(entity(1, { target: { ...Registry, nameL10n: null } })).label).toBe('Flares');
  });

  it('nothing is "not set"; a target without the right to it has a kind and no name or link', () => {
    expect(writesTo(entity(1)).kind).toBe('None');
    expect(writesTo(entity(1, { target: { ...Calculation, id: null, code: null, methodologyId: null, methodologyCode: null } }))).toEqual({
      kind: 'Calculation',
      label: null,
      methodology: null,
      href: null,
      methodologyHref: null,
    });
  });
});

describe('needs attention', () => {
  it('failed, never read or with a gap; an inactive one never, a degraded one does not', () => {
    expect(needsAttention(entity(1))).toBe(false);
    expect(needsAttention(entity(1, { lastRun: { ...Ok, status: 'Failed' } }))).toBe(true);
    expect(needsAttention(entity(1, { lastRun: null }))).toBe(true);
    expect(needsAttention(entity(1, { oldestGap: '2026-12-26T00:00:00Z' }))).toBe(true);
    expect(needsAttention(entity(1, { lastRun: { ...Ok, status: 'Degraded' } }))).toBe(false);
    const off = entity(1, { isActive: false, lastRun: null, oldestGap: '2026-12-26T00:00:00Z' });
    expect(needsAttention(off)).toBe(false);
    expect(ReadStates.filter((state) => inState(off, state))).toEqual(['inactive']);
  });

  it('puts problems first and inactive ones last', () => {
    const order = problemsFirst([
      entity(1),
      entity(2, { isActive: false, lastRun: null }),
      entity(3, { oldestGap: '2026-12-26T00:00:00Z' }),
      entity(4, { lastRun: { ...Ok, status: 'Failed' } }),
    ]).map((row) => row.id);
    expect(order[0]).toBe(4);
    expect(order.slice(1)).toEqual([3, 1, 2]);
  });
});

describe('the list on the left', () => {
  it('an item of a connection that is not in the list does not disappear: the connection stands by its code', () => {
    const nav = navConnections([source(1, 'PI_A')], [entity(1), entity(2, { dataSourceId: 8, dataSourceCode: 'GONE' })]);
    expect(nav.map((entry) => [entry.code, entry.items, entry.source === null])).toEqual([
      ['GONE', 1, true],
      ['PI_A', 1, false],
    ]);
  });

  it('a connection without items stays; active first, then those with problems, then by name', () => {
    const nav = navConnections(
      [source(1, 'A_OFF', { isActive: false }), source(2, 'B_OK'), source(3, 'C_REFUSED', { credentialsState: 'Rejected' }), source(4, 'D_GAP')],
      [entity(1, { dataSourceId: 4, dataSourceCode: 'D_GAP', lastRun: null })],
    );
    expect(nav.map((entry) => entry.code)).toEqual(['C_REFUSED', 'D_GAP', 'B_OK', 'A_OFF']);
    expect(nav.find((entry) => entry.code === 'D_GAP')?.attention).toBe(1);
    expect(nav.find((entry) => entry.code === 'B_OK')?.items).toBe(0);
  });
});

describe('filters', () => {
  const context: ReadListContext = {
    connectionNames: new Map([[1, 'Plant PI']]),
    schedules: new Map([[1, { cron: '0 0 5 * * ?', isEnabled: true } as unknown as CollectionSchedule]]),
  };
  const rows = [entity(1, { target: Calculation }), entity(2, { target: Registry }), entity(3)];
  const ids = (over: Record<string, unknown>): number[] =>
    filterReads(rows, { search: '', state: null, writes: null, schedule: null, ...over }, context).map((row) => row.id);

  it('search looks at the name, the code, the connection and the destination', () => {
    expect(ids({ search: 'name 2' })).toEqual([2]);
    expect(ids({ search: 'e3' })).toEqual([3]);
    expect(ids({ search: 'plant' })).toEqual([1, 2, 3]);
    expect(ids({ search: 'flare list' })).toEqual([2]);
    expect(ids({ search: 'flare-1' })).toEqual([1]);
  });

  it('destination and schedule', () => {
    expect(ids({ writes: 'None' })).toEqual([3]);
    expect(ids({ writes: 'Calculation' })).toEqual([1]);
    expect(ids({ schedule: '0 0 5 * * ?' })).toEqual([1]);
  });
});

describe('a draft', () => {
  it('has no schedule, no read and no destination', () => {
    const schedule = { id: 1 } as unknown as CollectionSchedule;
    expect(isDraft(entity(1, { lastRun: null }), undefined)).toBe(true);
    expect(isDraft(entity(1, { lastRun: null }), schedule)).toBe(false);
    expect(isDraft(entity(1), undefined)).toBe(false);
    expect(isDraft(entity(1, { lastRun: null, target: Registry }), undefined)).toBe(false);
  });
});

describe('"Read from ..."', () => {
  const gap = '2026-12-26T00:00:00Z';

  it('starts where the gap starts; not for an inactive item and not for one that fills a registry (it is not read by dates)', () => {
    expect(gapReadFrom(entity(1, { oldestGap: gap }))).toBe(gap);
    expect(gapReadFrom(entity(1))).toBeNull();
    expect(gapReadFrom(entity(1, { isActive: false, oldestGap: gap }))).toBeNull();
    expect(gapReadFrom(entity(1, { registryDefId: 3, oldestGap: gap }))).toBeNull();
  });
});

describe('the address', () => {
  const of = (search: string): URLSearchParams => new URLSearchParams(search);

  it('the connection is in ?panel=, and in ?connection= while a read is open in ?panel=', () => {
    expect(connectionOf(of('panel=PI_A'))).toBe('PI_A');
    expect(connectionOf(of('panel=run:7&connection=PI_A'))).toBe('PI_A');
    expect(connectionOf(of('panel=run:7'))).toBeNull();
    expect(connectionOf(of(''))).toBeNull();
  });

  it('an address from before the tabs opens the list it is about', () => {
    expect(impliedTab(of('panel=run:7'))).toBe('runs');
    expect(impliedTab(of('state=Failed'))).toBe('runs');
    expect(impliedTab(of('coverageStatus=ClosedPeriod'))).toBe('notApplied');
    expect(impliedTab(of('panel=PI_A'))).toBeNull();
  });
});
