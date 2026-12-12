import type { components } from '@/api/schema';
import { jobAuthor, jobDocumentName } from '@/features/jobs/JobFacts';
import { jobKindLabel } from '@/features/workflow/jobLabel';
import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';

/** Статистика продуктивності задач (`GET /jobs/statistics`). */
export type JobStatistics = components['schemas']['JobStatistics'];
export type JobStatisticsGroup = components['schemas']['JobStatisticsGroup'];
export type JobStatisticsTotals = components['schemas']['JobStatisticsTotals'];
export type JobStatisticsHour = components['schemas']['JobStatisticsHour'];
export type JobStatisticsSlowRun = components['schemas']['JobStatisticsSlowRun'];

/** Період статистики — календарний, щоб його можна було чесно порівняти з попереднім. */
export type PeriodKind = 'day' | 'week' | 'month';
export const PeriodKinds: readonly PeriodKind[] = ['day', 'week', 'month'];

/** Групування таблиці; значення — параметр `groupBy` сервера. */
export type GroupBy = 'type' | 'project' | 'document' | 'author';
export const Groupings: readonly GroupBy[] = ['type', 'project', 'document', 'author'];

export function periodKindOf(value: string | null): PeriodKind {
  return PeriodKinds.find((kind) => kind === value) ?? 'week';
}

export function groupByOf(value: string | null): GroupBy {
  return Groupings.find((grouping) => grouping === value) ?? 'type';
}

/** Вікно періоду в місцевому часі читача: `[from, to)` і початок попереднього періоду. */
export interface PeriodWindow {
  readonly from: Date;
  readonly to: Date;
  readonly compareFrom: Date;
}

function startOf(kind: PeriodKind, anchor: Date): Date {
  const day = new Date(anchor.getFullYear(), anchor.getMonth(), anchor.getDate());

  if (kind === 'month') return new Date(day.getFullYear(), day.getMonth(), 1);
  // Тиждень — з понеділка (ISO), як у звітних періодах; `getDay()` неділі — 0.
  if (kind === 'week') day.setDate(day.getDate() - ((day.getDay() + 6) % 7));

  return day;
}

/** Початок періоду, зсунутого на `steps` періодів (від'ємне — назад). Календарно: літній час не зсуває межу. */
function shifted(kind: PeriodKind, start: Date, steps: number): Date {
  if (kind === 'month') return new Date(start.getFullYear(), start.getMonth() + steps, 1);

  return new Date(start.getFullYear(), start.getMonth(), start.getDate() + steps * (kind === 'week' ? 7 : 1));
}

export function periodWindow(kind: PeriodKind, anchor: Date): PeriodWindow {
  const from = startOf(kind, anchor);

  return { from, to: shifted(kind, from, 1), compareFrom: shifted(kind, from, -1) };
}

/** Якір сусіднього періоду — для стрілок «попередній / наступний». */
export function shiftAnchor(kind: PeriodKind, anchor: Date, steps: number): Date {
  return shifted(kind, startOf(kind, anchor), steps);
}

/** Якір в адресі: `YYYY-MM-DD` місцевої дати (без часового поясу — це день календаря, а не момент). */
export function anchorParam(anchor: Date): string {
  const pad = (value: number): string => String(value).padStart(2, '0');

  return `${String(anchor.getFullYear())}-${pad(anchor.getMonth() + 1)}-${pad(anchor.getDate())}`;
}

/** Якір з адреси; негодящий рядок — сьогодні. */
export function anchorOf(value: string | null, now: Date): Date {
  const match = value === null ? null : /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (match === null) return now;

  const parsed = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]));

  return Number.isNaN(parsed.getTime()) ? now : parsed;
}

/** Підпис періоду: день, діапазон тижня або місяць із роком. */
export function periodLabel(kind: PeriodKind, window: PeriodWindow): string {
  if (kind === 'day') return formatDate(window.from, { dateStyle: 'full' });
  if (kind === 'month') return formatDate(window.from, { month: 'long', year: 'numeric' });

  const last = new Date(window.to.getFullYear(), window.to.getMonth(), window.to.getDate() - 1);

  return `${formatDate(window.from, { day: 'numeric', month: 'short' })} – ${formatDate(last, { dateStyle: 'medium' })}`;
}

/**
 * Тривалість словами: «< 1 s», «18 s», «4 m 10 s», «3 h 47 m». Старша одиниця з молодшою сусідньою — точніше око не
 * розрізняє, а довший рядок не вміщується в колонку.
 */
export function durationText(ms: number): string {
  const seconds = Math.round(ms / 1000);

  if (ms < 1000) return t('jobStats.durUnderSecond');
  if (seconds < 60) return t('jobStats.durSeconds', { s: seconds });

  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return t('jobStats.durMinutes', { m: minutes, s: seconds % 60 });

  const totalMinutes = Math.round(seconds / 60);

  return t('jobStats.durHours', { h: Math.floor(totalMinutes / 60), m: totalMinutes % 60 });
}

/** Зміна у відсотках до попереднього значення; `null` — порівнювати нема з чим. */
export function changePercent(now: number, before: number | null | undefined): number | null {
  if (before === null || before === undefined || before <= 0) return null;

  return Math.round(((now - before) / before) * 100);
}

/** «+22%» / «−8%» / «0%». Мінус — типографський, не дефіс. */
export function signedPercent(value: number): string {
  return `${value > 0 ? '+' : value < 0 ? '−' : ''}${String(Math.abs(value))}%`;
}

/** Назва групи та уточнення (другий рядок) — залежно від групування. */
export function groupName(group: JobStatisticsGroup, groupBy: GroupBy): { readonly primary: string; readonly secondary: string | null } {
  switch (groupBy) {
    case 'type':
      return { primary: kindLabel(group.jobCode ?? '', group.kind), secondary: null };
    case 'project':
      return { primary: projectLabel(group.projectId, group.projectCode), secondary: null };
    case 'document':
      return {
        primary: group.documentId === null ? t('jobStats.noDocument') : (jobDocumentName(group) ?? t('jobs.openDocument', { id: group.documentId })),
        secondary: group.projectId === null ? null : projectLabel(group.projectId, group.projectCode),
      };
    case 'author':
      return { primary: jobAuthor(group.userDisplayName), secondary: null };
  }
}

/** Назва типу задачі; перерахунок проєкту й документа — окремі назви, хоч код задачі в них один. */
export function kindLabel(jobCode: string, kind: string | null | undefined): string {
  if (kind === 'projectRecalculation') return t('jobStats.kindProjectRecalculation');
  if (kind === 'documentRecalculation') return t('jobStats.kindDocumentRecalculation');

  return jobKindLabel(jobCode);
}

function projectLabel(projectId: number | null | undefined, code: string | null | undefined): string {
  if (projectId === null || projectId === undefined) return t('jobStats.noProject');

  return code ?? `#${String(projectId)}`;
}

/** Фільтр журналу, що відповідає групі: рядок статистики веде в перелік задач цієї групи. */
export function journalSearchOf(group: JobStatisticsGroup, groupBy: GroupBy): string | null {
  const params = new URLSearchParams();

  if (groupBy === 'type' && group.jobCode !== null && group.jobCode !== undefined) params.set('type', group.jobCode);
  if (groupBy === 'project' && group.projectId !== null) params.set('project', String(group.projectId));
  if (groupBy === 'document' && group.documentKey !== null && group.documentKey !== undefined) params.set('q', group.documentKey);
  if (groupBy === 'author' && group.userDisplayName !== null && group.userDisplayName !== undefined) params.set('q', group.userDisplayName);

  const search = params.toString();

  return search === '' ? null : `?${search}`;
}

/** Пороги висновків: зміни, менші за них, — шум, а не подія. */
export const SlowerRatio = 1.25;
export const SlowerMinRuns = 5;
export const SlowerMinGainMs = 1000;
export const WaitAlertMs = 60_000;
export const FailedTimeAlertMs = 60_000;

export type Finding =
  | { readonly kind: 'slower'; readonly group: JobStatisticsGroup; readonly ratio: number }
  | { readonly kind: 'waited'; readonly hour: JobStatisticsHour; readonly hours: number }
  | { readonly kind: 'failedTime'; readonly failed: number; readonly failedMs: number };

/**
 * Висновки над показниками: що погіршилось проти попереднього періоду, коли задачі чекали в черзі, скільки часу пішло
 * на провали. Порожній перелік — блоку висновків немає.
 */
export function findingsOf(stats: JobStatistics): readonly Finding[] {
  const findings: Finding[] = [];

  // Найбільше відносне сповільнення серед груп, де запусків досить в ОБОХ періодах (один довгий запуск — не тренд).
  let slower: { group: JobStatisticsGroup; ratio: number } | null = null;
  for (const group of stats.groups) {
    const before = group.previousP95Ms;
    if (before === null || before === undefined || before <= 0) continue;
    if (group.runs < SlowerMinRuns || group.previousRuns < SlowerMinRuns) continue;
    if (group.p95Ms - before < SlowerMinGainMs) continue;

    const ratio = group.p95Ms / before;
    if (ratio >= SlowerRatio && (slower === null || ratio > slower.ratio)) slower = { group, ratio };
  }
  if (slower !== null) findings.push({ kind: 'slower', ...slower });

  const waited = stats.hours.filter((hour) => hour.maxWaitMs >= WaitAlertMs);
  const worst = waited.reduce<JobStatisticsHour | null>((top, hour) => (top === null || hour.maxWaitMs > top.maxWaitMs ? hour : top), null);
  if (worst !== null) findings.push({ kind: 'waited', hour: worst, hours: waited.length });

  if (stats.totals.failed > 0 && stats.totals.failedMs >= FailedTimeAlertMs) {
    findings.push({ kind: 'failedTime', failed: stats.totals.failed, failedMs: stats.totals.failedMs });
  }

  return findings;
}

/** Клітинка карти навантаження: година одного дня. */
export interface HeatCell {
  readonly hour: number;
  readonly busyMs: number;
  readonly runs: number;
  readonly maxWaitMs: number;

  /** Частка від найзавантаженішої години періоду, 0–1. */
  readonly level: number;
}

export interface HeatRow {
  readonly day: Date;
  readonly cells: readonly HeatCell[];
}

/**
 * Година доби як НОМЕР стовпця карти (0–23): скільки повних годин минуло від місцевої півночі. Це індекс, а не запис
 * часу (`D15-09`); у добу переходу на літній час стовпці після переходу зсунуті на годину — для карти навантаження
 * це несуттєво.
 */
function hourOfDay(date: Date): number {
  const midnight = new Date(date.getFullYear(), date.getMonth(), date.getDate());

  return Math.min(23, Math.floor((date.getTime() - midnight.getTime()) / 3_600_000));
}

/**
 * Карта «день × година» в місцевому часі читача. Сервер віддає години UTC лише там, де щось було; тут вони лягають
 * у повну сітку періоду. Година переходу на літній/зимовий час просто отримує дві години UTC або жодної.
 */
export function heatRows(hours: readonly JobStatisticsHour[], window: PeriodWindow): readonly HeatRow[] {
  const byCell = new Map<string, { busyMs: number; runs: number; maxWaitMs: number }>();
  const keyOf = (date: Date): string => `${anchorParam(date)}T${String(hourOfDay(date))}`;

  for (const hour of hours) {
    const key = keyOf(new Date(hour.start));
    const cell = byCell.get(key) ?? { busyMs: 0, runs: 0, maxWaitMs: 0 };

    byCell.set(key, {
      busyMs: cell.busyMs + hour.busyMs,
      runs: cell.runs + hour.runs,
      maxWaitMs: Math.max(cell.maxWaitMs, hour.maxWaitMs),
    });
  }

  const peak = Math.max(0, ...[...byCell.values()].map((cell) => cell.busyMs));
  const rows: HeatRow[] = [];

  for (let day = new Date(window.from); day < window.to; day = new Date(day.getFullYear(), day.getMonth(), day.getDate() + 1)) {
    const cells: HeatCell[] = [];

    for (let hour = 0; hour < 24; hour += 1) {
      const cell = byCell.get(`${anchorParam(day)}T${String(hour)}`) ?? { busyMs: 0, runs: 0, maxWaitMs: 0 };

      cells.push({ hour, ...cell, level: peak === 0 ? 0 : cell.busyMs / peak });
    }

    rows.push({ day, cells });
  }

  return rows;
}
