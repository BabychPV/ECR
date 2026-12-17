import { EcrApiError } from '@/api/client';
import type { PipelineStepState } from '@/features/pipeline/pipelineSteps';
import { t } from '@/shared/i18n';
import type { CalcSubjectPipeline, CalcSubjectPipelineStep, CalcSubjectResult, CalcSubjectStream, CalcSubjectSyncState } from './api';

/**
 * Модель розділу «Зовнішні розрахунки» — чисті функції без знання конкретного потоку (DESIGN calc-universal-pi §0):
 * порожня конфігурація, людський опис cron, стан кроків ланцюга з відповіді `…/pipeline` і зведення результатів у рядки.
 * ⛔ Жодних кодів потоків, форм чи назв колонок: усе, що тут є, — загальні механізми над конфігурацією.
 */

/** Потік без налаштування: старий розрахунок із власним запитом (не потік) — сервер віддає 404 на `…/pipeline` і `…/stream`. */
export function isNotStream(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 404;
}

/** ✎ fx-live-b64-meds (AC-2): сервер віддає розрахунку без потоку 200 з порожнім ланцюгом (без 404 у консолі). */
export function isEmptyChain(pipeline: CalcSubjectPipeline | undefined): boolean {
  return pipeline !== undefined && pipeline.steps.length === 0;
}

export const OPS = ['Equals', 'StartsWith', 'Contains', 'IsEmpty', 'Any'] as const;
export const GRAINS = ['Event', 'Day', 'Month'] as const;
export const DATA_TYPES = ['Text', 'Number', 'Date'] as const;
export const VIEW_KINDS = ['Input', 'Output', 'Permit', 'Service'] as const;

/** Порожній потік для майстра «Новий потік»: адмін заповнює все з нуля. */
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

/** Людський опис cron (5 полів): типові форми словами, решта — «за власним розкладом». `null` — порожньо. */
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

/** Кроки ланцюга, які сервер ще не віддає в `…/pipeline`: показуються як «ще недоступно». */
export type ChainKey = 'source' | 'receive' | 'calc' | 'permit' | 'datasets';
export const CHAIN: readonly ChainKey[] = ['source', 'receive', 'calc', 'permit', 'datasets'];

export interface ChainStep {
  readonly key: ChainKey;
  readonly state: PipelineStepState;
  /** Головне число кроку (рядків / результатів); `null` — крок не рахує. */
  readonly points: number | null;
  /** `false` — сервер цього кроку ще не віддає. */
  readonly available: boolean;
}

function count(steps: readonly CalcSubjectPipelineStep[], key: string): number {
  return steps.filter((s) => s.step === key).reduce((sum, s) => sum + s.count, 0);
}

/** Крок `step` відповіді ланцюга (перший із таким ім'ям). */
export function stepOf(pipeline: CalcSubjectPipeline | undefined, key: string): CalcSubjectPipelineStep | undefined {
  return pipeline?.steps.find((s) => s.step === key);
}

/**
 * Стан п'яти кроків із відповіді сервера. Перший крок, що звузив набір до нуля, — `zero` (рамка й текст причини);
 * наступні — `idle` (їхньої вини немає), як у «Конвеєрі даних».
 */
export function chainOf(
  pipeline: CalcSubjectPipeline | undefined,
  syncState?: CalcSubjectSyncState,
  /** ✎ fx-live-b72-meds (AC-1): новий синк уже йде — крок «Джерело» не показує FAILED минулого прогону. */
  syncActive = false,
): ChainStep[] {
  const steps = pipeline?.steps ?? [];
  const status = stepOf(pipeline, 'source')?.label ?? syncState?.lastStatus ?? 'Never';
  const stored = count(steps, 'stored');
  const results = count(steps, 'results');
  const hasPermit = steps.some((s) => s.step === 'permitMatched' || s.step === 'permitUnknown');
  const matched = count(steps, 'permitMatched');
  const unknown = count(steps, 'permitUnknown');
  // `reportView` — вʼюха `rpt.cs_<Код>`, з якої читають звітні набори потоку (✎ calc-pi-2b).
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
    // ✎ fx-live-b70-meds: збережені рядки — це «одержано», навіть коли останній синк Failed (тайм-аут PI): невдача синку —
    // попередження, а не «дані не доходять». Idle — лише коли рядків немає, а джерело ще не відпрацювало.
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
  // ✎ all1217-pi-data-flow (дефект людини 17.12): синк іде — «дані не доходять» (idle) неправда, дані якраз ідуть; показуємо
  // «синхронізується…». Решта станів (ok/warn/zero/off) — як були: вони про вже збережене.
  return syncActive ? steps5.map((s) => (s.state === 'idle' ? { ...s, state: 'syncing' } : s)) : steps5;
}

/** Одиниця результату для показу: безрозмірна «one» — не підпис («0,00000193 one»), а відсутність одиниці. */
export function displayUnit(unitCode: string | undefined | null): string {
  return unitCode === undefined || unitCode === null || unitCode === 'one' ? '' : unitCode;
}

/** Один рядок таблиці «вхід | розраховане | дозвіл»: результати, зведені за ключем рядка джерела. */
export interface RowGroup {
  readonly key: string;
  readonly outputs: readonly CalcSubjectResult[];
}

/** Зводить плоскі результати прогону в рядки за `sourceRowKey` (порядок першої появи). */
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

/** Додає у вигляд колонки Input з колонок preview, яких там ще немає («Заповнити з останнього синку»). */
export function fillViewColumns(stream: CalcSubjectStream, columns: readonly string[]): CalcSubjectStream['viewColumns'] {
  const known = new Set(stream.viewColumns.map((c) => c.sourceName.toLowerCase()));
  const added = [...columns, ...stream.slots.map((s) => s.name)]
    .filter((name) => name.length > 0 && !known.has(name.toLowerCase()))
    .map((name) => ({ columnName: name, dataType: 'Text', isVisible: true, kind: 'Input', sourceName: name }));
  return [...stream.viewColumns, ...added];
}
