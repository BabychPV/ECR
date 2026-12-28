import type { UnitRef } from '@/api/types';
import { unitNameById } from '@/features/units/unitChoice';
import { humanizeUnitCode } from '@/features/units/unitFormat';
import { EcrApiError } from '@/api/client';
import type { PipelineStepState } from '@/features/pipeline/pipelineSteps';
import { t } from '@/shared/i18n';
import type { CalcSubjectPipeline, CalcSubjectPipelineStep, CalcSubjectResult, CalcSubjectStream, CalcSubjectSyncState } from './api';

/**
 * Model of the «External calculations» section — pure functions with no knowledge of a concrete stream (DESIGN calc-universal-pi §0):
 * empty configuration, human description of cron, chain step state from the `…/pipeline` response and result roll-up into rows.
 * ⛔ No stream codes, forms or column names: everything here is a general mechanism over configuration.
 */

/** A stream without settings: an old calculation with its own query (not a stream) — the server returns 404 on `…/pipeline` and `…/stream`. */
export function isNotStream(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 404;
}

/** ✎ fx-live-b64-meds (AC-2): for a calculation without a stream the server returns 200 with an empty chain (no 404 in the console). */
export function isEmptyChain(pipeline: CalcSubjectPipeline | undefined): boolean {
  return pipeline !== undefined && pipeline.steps.length === 0;
}

export const OPS = ['Equals', 'StartsWith', 'Contains', 'IsEmpty', 'Any'] as const;
export const GRAINS = ['Event', 'Day', 'Month'] as const;
export const DATA_TYPES = ['Text', 'Number', 'Date'] as const;
export const VIEW_KINDS = ['Input', 'Output', 'Permit', 'Service'] as const;

/** Empty stream for the «New stream» wizard: the admin fills everything from scratch. */
export function emptyStream(): CalcSubjectStream {
  return {
    code: '',
    dataSourceId: 0,
    dateColumn: null,
    eventIdColumn: '',
    grain: 'Event',
    id: null,
    isActive: true,
    keyColumns: [],
    methodologyId: null,
    modifiedColumn: null,
    name: '',
    permitFormColumn: null,
    permitRules: [],
    permitTypeCode: null,
    projects: [],
    query: null,
    queryOverridden: false,
    rangeColumn: null,
    rowMethodologies: [],
    scheduleCron: null,
    shadowOfId: null,
    slots: [],
    sourceEntityId: 0,
    unpackColumnPattern: null,
    unpackDropWithoutSeparator: false,
    unpackKeySlots: null,
    unpackKind: 'None',
    unpackSeparator: null,
    viewColumns: [],
  };
}

/** Human description of cron (5 fields): typical forms in words, the rest — «on its own schedule». `null` — empty. */
export function describeCron(cron: string | null): string | null {
  const text = (cron ?? '').trim();
  if (text.length === 0) return null;
  const parts = text.split(/\s+/);
  if (parts.length !== 5) return t('extcalc.cron.custom', { cron: text });
  const [minute = '', hour = '', dom = '', month = '', dow = ''] = parts;
  const num = /^\d{1,2}$/;
  const pad = (value: string): string => value.padStart(2, '0');
  const every = (value: string): number | null => (/^\*\/\d+$/.test(value) ? Number(value.slice(2)) : null);
  if (dom === '*' && month === '*' && dow === '*') {
    if (num.test(minute) && num.test(hour)) return t('extcalc.cron.daily', { time: `${pad(hour)}:${pad(minute)}` });
    const minutes = every(minute);
    if (minutes !== null && hour === '*') return t('extcalc.cron.everyMinutes', { count: minutes });
    const hours = every(hour);
    if (hours !== null && num.test(minute)) return t('extcalc.cron.everyHours', { count: hours, minute: pad(minute) });
    if (num.test(minute) && hour === '*') return t('extcalc.cron.hourly', { minute: pad(minute) });
  }
  return t('extcalc.cron.custom', { cron: text });
}

/** Chain steps the server does not return in `…/pipeline` yet: shown as «not available yet». */
export type ChainKey = 'source' | 'receive' | 'calc' | 'permit' | 'datasets';
export const CHAIN: readonly ChainKey[] = ['source', 'receive', 'calc', 'permit', 'datasets'];

export interface ChainStep {
  readonly key: ChainKey;
  readonly state: PipelineStepState;
  /** Main number of a step (rows / results); `null` — the step does not count. */
  readonly points: number | null;
  /** `false` — the server does not return this step yet. */
  readonly available: boolean;
}

function count(steps: readonly CalcSubjectPipelineStep[], key: string): number {
  return steps.filter((s) => s.step === key).reduce((sum, s) => sum + s.count, 0);
}

/** Step `step` of the chain response (the first with such a name). */
export function stepOf(pipeline: CalcSubjectPipeline | undefined, key: string): CalcSubjectPipelineStep | undefined {
  return pipeline?.steps.find((s) => s.step === key);
}

/**
 * State of the five steps from the server response. The first step that narrowed the set to zero is `zero` (frame and reason text);
 * the following are `idle` (not their fault), as in the «Data pipeline».
 */
export function chainOf(
  pipeline: CalcSubjectPipeline | undefined,
  syncState?: CalcSubjectSyncState,
  /** ✎ fx-live-b72-meds (AC-1): a new sync is already running — the «Source» step does not show FAILED of the previous run. */
  syncActive = false,
): ChainStep[] {
  const steps = pipeline?.steps ?? [];
  const status = stepOf(pipeline, 'source')?.label ?? syncState?.lastStatus ?? 'Never';
  const stored = count(steps, 'stored');
  const results = count(steps, 'results');
  const hasPermit = steps.some((s) => s.step === 'permitMatched' || s.step === 'permitUnknown');
  const matched = count(steps, 'permitMatched');
  const unknown = count(steps, 'permitUnknown');
  // `reportView` — the view `rpt.cs_<Code>` from which the stream's report sets are read (✎ calc-pi-2b).
  const hasDatasets = steps.some((s) => s.step === 'reportView');

  const settledState: PipelineStepState = status === 'Failed' ? 'error' : status === 'Never' ? 'idle' : 'ok';
  const source: ChainStep = {
    key: 'source',
    points: syncState?.sourceRows ?? stepOf(pipeline, 'source')?.count ?? null,
    state: syncActive ? 'idle' : settledState,
    available: true,
  };
  const receiveWarn = count(steps, 'deletesSkipped') + count(steps, 'slotsDropped') + count(steps, 'approvedConflicts') > 0;
  const receive: ChainStep = {
    key: 'receive',
    points: stored,
    // ✎ fx-live-b70-meds: stored rows mean «received» even when the last sync is Failed (PI timeout): a sync failure is
    // a warning, not «data is not arriving». Idle — only when there are no rows and the source has not worked yet.
    state: stored > 0 ? (settledState !== 'ok' || receiveWarn ? 'warn' : 'ok') : settledState !== 'ok' ? 'idle' : 'zero',
    available: true,
  };
  const calcState = (): PipelineStepState => {
    if (receive.state === 'zero' || receive.state === 'idle') return 'idle';
    if (results === 0) return 'zero';
    return count(steps, 'rejectedRows') > 0 ? 'warn' : 'ok';
  };
  const calc: ChainStep = { key: 'calc', points: results, state: calcState(), available: true };
  const steps5: ChainStep[] = [
    source,
    receive,
    calc,
    {
      key: 'permit',
      points: hasPermit ? matched : null,
      state: !hasPermit ? 'off' : calc.state === 'idle' || calc.state === 'zero' ? 'idle' : unknown > 0 ? 'warn' : 'ok',
      available: hasPermit,
    },
    {
      key: 'datasets',
      points: null,
      state: !hasDatasets ? 'off' : calc.state === 'ok' || calc.state === 'warn' ? 'ok' : 'idle',
      available: hasDatasets,
    },
  ];
  // ✎ all1217-pi-data-flow (human defect 17.12): a sync is running — «data is not arriving» (idle) is untrue, data is just arriving; show
  // «synchronizing…». The remaining states (ok/warn/zero/off) are as they were: they concern what is already stored.
  return syncActive ? steps5.map((s) => (s.state === 'idle' ? { ...s, state: 'syncing' } : s)) : steps5;
}

/** Result unit for display: the dimensionless «one» is not a label («0,00000193 one») but the absence of a unit. */
export function displayUnit(unitCode: string | undefined | null, units: readonly UnitRef[] = []): string {
  if (unitCode === undefined || unitCode === null || unitCode === 'one') return '';
  const unit = units.find(({ code }) => code === unitCode);

  // The name a unit has on every page; without the catalogue - the readable code.
  return (unit === undefined ? undefined : unitNameById(units, unit.id)) ?? humanizeUnitCode(unitCode);
}

/** One row of the «input | calculated | permit» table: results grouped by the source row key. */
export interface RowGroup {
  readonly key: string;
  readonly outputs: readonly CalcSubjectResult[];
}

/** Groups flat run results into rows by `sourceRowKey` (order of first appearance). */
export function groupResultRows(items: readonly CalcSubjectResult[]): RowGroup[] {
  const map = new Map<string, CalcSubjectResult[]>();
  for (const item of items) {
    const key = item.sourceRowKey ?? '';
    const list = map.get(key);
    if (list === undefined) map.set(key, [item]);
    else list.push(item);
  }
  return [...map.entries()].map(([key, outputs]) => ({ key, outputs }));
}

/** Adds Input columns to the view from preview columns that are not there yet («Fill from the last sync»). */
export function fillViewColumns(stream: CalcSubjectStream, columns: readonly string[]): CalcSubjectStream['viewColumns'] {
  const known = new Set(stream.viewColumns.map((c) => c.sourceName.toLowerCase()));
  const added = [...columns, ...stream.slots.map((s) => s.name)]
    .filter((name) => name.length > 0 && !known.has(name.toLowerCase()))
    .map((name) => ({ columnName: name, dataType: 'Text', isVisible: true, kind: 'Input', sourceName: name }));
  return [...stream.viewColumns, ...added];
}
