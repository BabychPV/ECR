import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import type { DataSource } from '../dataSourceApi';
import { dataSourceName } from '../dataSourceName';
import type { CollectionSchedule } from '../scheduleApi';
import { sourceEntityLabel } from '../sourceEntityKind';

/**
 * The Sources page (F294, mock-up `sources-2812`) - pure logic without React: what needs attention, in what order it stands, what the
 * counters count and what the left list says.
 */

/** The state counters above the list, in the order drawn. */
export const ReadStates = ['failed', 'gap', 'never', 'inactive'] as const;
export type ReadState = (typeof ReadStates)[number];

type StateFields = Pick<SourceEntityStatus, 'isActive' | 'lastRun' | 'oldestGap' | 'readElsewhereAt' | 'readElsewhereFailed'>;

/** The last read failed, that of a collection run or of the item's own synchronisation (F369). */
export function lastReadFailed(entity: Pick<SourceEntityStatus, 'lastRun' | 'readElsewhereFailed'>): boolean {
  return entity.lastRun === null ? entity.readElsewhereFailed === true : entity.lastRun?.status === 'Failed';
}

/** Nobody read it by any route: events, registries and streams are read without a collection run (F359). */
function neverRead(entity: Pick<SourceEntityStatus, 'lastRun' | 'readElsewhereAt'>): boolean {
  return entity.lastRun === null && (entity.readElsewhereAt ?? null) === null;
}

/** An inactive item is counted only as inactive: nothing is collected from it, so nothing is wrong with it (as in Health). */
export function inState(entity: StateFields, state: ReadState): boolean {
  if (state === 'inactive') return !entity.isActive;
  if (!entity.isActive) return false;
  if (state === 'failed') return lastReadFailed(entity);

  return state === 'gap' ? entity.oldestGap !== null : neverRead(entity);
}

/** The rule of Health (`SourcesHealthCheck`): the last read failed, there was none, or there is a gap. */
export function needsAttention(entity: StateFields): boolean {
  return inState(entity, 'failed') || inState(entity, 'gap') || inState(entity, 'never');
}

export function readStateOf(param: string | null): ReadState | null {
  return ReadStates.find((state) => state === param) ?? null;
}

/** Problems first: inactive last, then what needs attention, failed before the rest, then the order of the server. */
export function problemsFirst(rows: readonly SourceEntityStatus[]): SourceEntityStatus[] {
  const rank = (entity: SourceEntityStatus): number =>
    !entity.isActive ? 3 : inState(entity, 'failed') ? 0 : needsAttention(entity) ? 1 : 2;

  return [...rows].sort((left, right) => rank(left) - rank(right));
}

/** Where an item writes, for the reader: the server names it in `target` (a name only with the right to see it). */
export interface WritesTo {
  readonly kind: 'Calculation' | 'Registry' | 'None';
  /** `null` - there is a destination, but the reader may not see which. */
  readonly label: string | null;
  readonly methodology: string | null;
  readonly href: string | null;
  readonly methodologyHref: string | null;
}

const Nowhere: WritesTo = { kind: 'None', label: null, methodology: null, href: null, methodologyHref: null };

export function writesTo(entity: Pick<SourceEntityStatus, 'target'>): WritesTo {
  const target = entity.target;
  if (target === null || target === undefined) return Nowhere;
  if (target.kind === 'Registry') {
    const name = target.nameL10n === null || target.nameL10n === undefined ? '' : localized(target.nameL10n);

    return {
      ...Nowhere,
      kind: 'Registry',
      label: name.length > 0 ? name : target.code,
      href: target.code === null ? null : `/admin/registries?code=${encodeURIComponent(target.code)}`,
    };
  }

  return {
    kind: 'Calculation',
    label: target.code,
    methodology: target.methodologyCode ?? null,
    href: target.id === null ? null : externalCalcHref(target.id),
    methodologyHref: target.methodologyId == null ? null : `/admin/methodologies/${String(target.methodologyId)}/versions`,
  };
}

/**
 * What "Read now" starts (F391): the collection, or the synchronisation of the calculation that reads the item (a view of a stream is not
 * collected); `null` - nothing reads the item.
 */
export function readerOf(
  entity: Pick<SourceEntityStatus, 'collectsNothing' | 'target'>,
): { readonly kind: 'Collection' } | { readonly kind: 'Calculation'; readonly id: number | null } | null {
  if (entity.collectsNothing !== true) return { kind: 'Collection' };

  return entity.target?.kind === 'Calculation' ? { kind: 'Calculation', id: entity.target.id } : null;
}

/** A calculation card on the "External calculations" page. */
export function externalCalcHref(id: number): string {
  return `/admin/external-calculations?panel=subject-${String(id)}`;
}

/** Schedule in human language; none - "manual only". */
export function scheduleText(schedule: Pick<CollectionSchedule, 'isEnabled' | 'cron'> | undefined): string {
  if (schedule === undefined) return t('piWizard.byHand');
  if (!schedule.isEnabled) return t('sources.cards.paused');
  if (schedule.cron === '0 0 * * * ?') return t('piWizard.everyHour');
  if (schedule.cron === '0 0 6 * * ?') return t('sources.cards.daily6');

  return schedule.cron;
}

/** Draft: the item is created (e.g. by the wizard's probe read), but there is no schedule, read or destination yet. */
export function isDraft(
  entity: Pick<SourceEntityStatus, 'lastRun' | 'readElsewhereAt' | 'target'>,
  schedule: CollectionSchedule | undefined,
): boolean {
  return neverRead(entity) && (entity.target ?? null) === null && schedule === undefined;
}

/** What the filters above the list have chosen. */
export interface ReadFilters {
  readonly search: string;
  readonly state: ReadState | null;
  /** `Calculation`, `Registry` or `None`. */
  readonly writes: string | null;
  /** The text of the schedule (`scheduleText`). */
  readonly schedule: string | null;
}

export interface ReadListContext {
  readonly connectionNames: ReadonlyMap<number, string>;
  readonly schedules: ReadonlyMap<number, CollectionSchedule>;
}

export function connectionNameOf(entity: Pick<SourceEntityStatus, 'dataSourceId' | 'dataSourceCode'>, names: ReadonlyMap<number, string>): string {
  return names.get(entity.dataSourceId) ?? entity.dataSourceCode;
}

/** Search looks at what the row shows: name, code, connection and destination. */
export function filterReads(
  rows: readonly SourceEntityStatus[],
  filters: ReadFilters,
  context: ReadListContext,
): SourceEntityStatus[] {
  const needle = filters.search.trim().toLocaleLowerCase();

  return rows.filter((entity) => {
    if (filters.state !== null && !inState(entity, filters.state)) return false;
    const target = writesTo(entity);
    if (filters.writes !== null && target.kind !== filters.writes) return false;
    if (filters.schedule !== null && scheduleText(context.schedules.get(entity.id)) !== filters.schedule) return false;
    if (needle.length === 0) return true;

    return [sourceEntityLabel(entity), entity.code, connectionNameOf(entity, context.connectionNames), target.label, target.methodology].some(
      (text) => (text ?? '').toLocaleLowerCase().includes(needle),
    );
  });
}

/** One entry of the left list. */
export interface NavConnection {
  readonly code: string;
  readonly name: string;
  readonly transport: string;
  readonly isActive: boolean;
  /** The connection itself; `null` - it is not in the list (no right to it, or it is deleted), only its items are. */
  readonly source: DataSource | null;
  readonly items: number;
  readonly attention: number;
  /** The source refused the password, or the password cannot be read. */
  readonly credentials: 'Rejected' | 'Unreadable' | null;
}

/** Active first, then those that need attention, then by name. */
export function navConnections(connections: readonly DataSource[], entities: readonly SourceEntityStatus[]): NavConnection[] {
  const own = new Map<number, SourceEntityStatus[]>();
  for (const entity of entities) {
    const list = own.get(entity.dataSourceId);
    if (list === undefined) own.set(entity.dataSourceId, [entity]);
    else list.push(entity);
  }

  const result: NavConnection[] = connections.map((source) => {
    const items = own.get(source.id) ?? [];
    own.delete(source.id);
    const state = source.credentialsState;

    return {
      code: source.code,
      name: dataSourceName(source),
      transport: source.transport,
      isActive: source.isActive,
      source,
      items: items.length,
      attention: items.filter(needsAttention).length,
      credentials: state === 'Rejected' || state === 'Unreadable' ? state : null,
    };
  });
  for (const [id, items] of own) {
    const code = items[0]?.dataSourceCode ?? String(id);
    result.push({
      code,
      name: code,
      transport: items[0]?.transport ?? '',
      isActive: true,
      source: null,
      items: items.length,
      attention: items.filter(needsAttention).length,
      credentials: null,
    });
  }

  const rank = (entry: NavConnection): number => (entry.isActive ? 0 : 2) + (entry.attention > 0 || entry.credentials !== null ? 0 : 1);

  return result.sort((left, right) => rank(left) - rank(right) || left.name.localeCompare(right.name));
}

/** Product names of the ways to a source; an unknown one is shown as the server names it. */
export function transportLabel(transport: string): string {
  if (transport === 'PiSqlClient') return 'PI SQL Client';
  if (transport === 'PiWebApi') return 'PI Web API';

  return transport === 'Sql' ? 'SQL' : transport;
}

/** From this many days on "Read from ..." asks first. */
export const LongReadDays = 7;

/** "Read from ...": the moment the reading stopped; `null` - there is no gap to close, its item is not read by dates, or what stopped is a deletion. */
export function gapReadFrom(entity: SourceEntityStatus): string | null {
  if (!entity.isActive || entity.oldestGap === null || entity.registryDefId != null || entity.removalBlocked === true) return null;

  return entity.oldestGap;
}

/** Whole days from this moment to now, at least one. */
export function daysSince(from: string, now: Date): number {
  return Math.max(1, Math.ceil((now.getTime() - Date.parse(from)) / 86_400_000));
}
