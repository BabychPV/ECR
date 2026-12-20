import type { components } from '@/api/schema';
import { jobAuthor, jobDocumentName } from '@/features/jobs/JobFacts';
import { jobKindLabel } from '@/features/workflow/jobLabel';
import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';

/** Job productivity statistics (`GET /jobs/statistics`). */
export type JobStatistics = components['schemas']['JobStatistics'];
export type JobStatisticsGroup = components['schemas']['JobStatisticsGroup'];
export type JobStatisticsTotals = components['schemas']['JobStatisticsTotals'];
export type JobStatisticsHour = components['schemas']['JobStatisticsHour'];
export type JobStatisticsSlowRun = components['schemas']['JobStatisticsSlowRun'];

/** Statistics period — calendar-based, so that it can be fairly compared with the previous one. */
export type PeriodKind = 'day' | 'week' | 'month';
export const PeriodKinds: readonly PeriodKind[] = ['day', 'week', 'month'];

/** Table grouping; the value is the server's `groupBy` parameter. */
export type GroupBy = 'type' | 'project' | 'document' | 'author';
export const Groupings: readonly GroupBy[] = ['type', 'project', 'document', 'author'];

export function periodKindOf(value: string | null): PeriodKind {
  return PeriodKinds.find((kind) => kind === value) ?? 'week';
}

export function groupByOf(value: string | null): GroupBy {
  return Groupings.find((grouping) => grouping === value) ?? 'type';
}

/** Period window in the reader's local time: `[from, to)` and the start of the previous period. */
export interface PeriodWindow {
  readonly from: Date;
  readonly to: Date;
  readonly compareFrom: Date;
}

function startOf(kind: PeriodKind, anchor: Date): Date {
  const day = new Date(anchor.getFullYear(), anchor.getMonth(), anchor.getDate());

  if (kind === 'month') return new Date(day.getFullYear(), day.getMonth(), 1);
  // The week starts on Monday (ISO), as in reporting periods; `getDay()` of Sunday is 0.
  if (kind === 'week') day.setDate(day.getDate() - ((day.getDay() + 6) % 7));

  return day;
}

/** Start of a period shifted by `steps` periods (negative — back). Calendar-wise: daylight saving does not shift the boundary. */
function shifted(kind: PeriodKind, start: Date, steps: number): Date {
  if (kind === 'month') return new Date(start.getFullYear(), start.getMonth() + steps, 1);

  return new Date(start.getFullYear(), start.getMonth(), start.getDate() + steps * (kind === 'week' ? 7 : 1));
}

export function periodWindow(kind: PeriodKind, anchor: Date): PeriodWindow {
  const from = startOf(kind, anchor);

  return { from, to: shifted(kind, from, 1), compareFrom: shifted(kind, from, -1) };
}

/** Anchor of the neighbouring period — for the "previous / next" arrows. */
export function shiftAnchor(kind: PeriodKind, anchor: Date, steps: number): Date {
  return shifted(kind, startOf(kind, anchor), steps);
}

/** Anchor in the address: `YYYY-MM-DD` of the local date (no time zone — this is a calendar day, not a moment). */
export function anchorParam(anchor: Date): string {
  const pad = (value: number): string => String(value).padStart(2, '0');

  return `${String(anchor.getFullYear())}-${pad(anchor.getMonth() + 1)}-${pad(anchor.getDate())}`;
}

/** Anchor from the address; an invalid string — today. */
export function anchorOf(value: string | null, now: Date): Date {
  const match = value === null ? null : /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (match === null) return now;

  const parsed = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]));

  return Number.isNaN(parsed.getTime()) ? now : parsed;
}

/** Period label: a day, a week range or a month with the year. */
export function periodLabel(kind: PeriodKind, window: PeriodWindow): string {
  if (kind === 'day') return formatDate(window.from, { dateStyle: 'full' });
  if (kind === 'month') return formatDate(window.from, { month: 'long', year: 'numeric' });

  const last = new Date(window.to.getFullYear(), window.to.getMonth(), window.to.getDate() - 1);

  return `${formatDate(window.from, { day: 'numeric', month: 'short' })} – ${formatDate(last, { dateStyle: 'medium' })}`;
}

/**
 * Duration in words: "< 1 s", "18 s", "4 m 10 s", "3 h 47 m". The larger unit with the next smaller one — the eye does not
 * distinguish more precisely, and a longer string does not fit in the column.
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

/** Change in percent relative to the previous value; `null` — nothing to compare with. */
export function changePercent(now: number, before: number | null | undefined): number | null {
  if (before === null || before === undefined || before <= 0) return null;

  return Math.round(((now - before) / before) * 100);
}

/** "+22%" / "−8%" / "0%". The minus is typographic, not a hyphen. */
export function signedPercent(value: number): string {
  return `${value > 0 ? '+' : value < 0 ? '−' : ''}${String(Math.abs(value))}%`;
}

/** Group name and clarification (second line) — depending on the grouping. */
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

/** Job type name; project and document recalculation have separate names, although they share one job code. */
export function kindLabel(jobCode: string, kind: string | null | undefined): string {
  if (kind === 'projectRecalculation') return t('jobStats.kindProjectRecalculation');
  if (kind === 'documentRecalculation') return t('jobStats.kindDocumentRecalculation');

  return jobKindLabel(jobCode);
}

function projectLabel(projectId: number | null | undefined, code: string | null | undefined): string {
  if (projectId === null || projectId === undefined) return t('jobStats.noProject');

  return code ?? `#${String(projectId)}`;
}

/** Log filter corresponding to the group: a statistics row leads to the job list of this group. */
export function journalSearchOf(group: JobStatisticsGroup, groupBy: GroupBy): string | null {
  const params = new URLSearchParams();

  if (groupBy === 'type' && group.jobCode !== null && group.jobCode !== undefined) params.set('type', group.jobCode);
  if (groupBy === 'project' && group.projectId !== null) params.set('project', String(group.projectId));
  if (groupBy === 'document' && group.documentKey !== null && group.documentKey !== undefined) params.set('q', group.documentKey);
  if (groupBy === 'author' && group.userDisplayName !== null && group.userDisplayName !== undefined) params.set('q', group.userDisplayName);

  const search = params.toString();

  return search === '' ? null : `?${search}`;
}

/** Conclusion thresholds: changes smaller than these are noise, not an event. */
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
 * Conclusions over the metrics: what got worse compared with the previous period, when jobs waited in the queue, how much time went
 * on failures. An empty list — there is no conclusions block.
 */
export function findingsOf(stats: JobStatistics): readonly Finding[] {
  const findings: Finding[] = [];

  // The largest relative slowdown among groups where there are enough runs in BOTH periods (one long run is not a trend).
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

/** Workload map cell: an hour of one day. */
export interface HeatCell {
  readonly hour: number;
  readonly busyMs: number;
  readonly runs: number;
  readonly maxWaitMs: number;

  /** Share of the busiest hour of the period, 0–1. */
  readonly level: number;
}

export interface HeatRow {
  readonly day: Date;
  readonly cells: readonly HeatCell[];
}

/**
 * Hour of the day as the column NUMBER of the map (0–23): how many full hours have passed since local midnight. This is an index, not a record
 * of time (`D15-09`); on the daylight saving transition day the columns after the transition are shifted by an hour — for the workload map
 * this is insignificant.
 */
function hourOfDay(date: Date): number {
  const midnight = new Date(date.getFullYear(), date.getMonth(), date.getDate());

  return Math.min(23, Math.floor((date.getTime() - midnight.getTime()) / 3_600_000));
}

/**
 * "Day × hour" map in the reader's local time. The server returns UTC hours only where something happened; here they fall
 * into the full grid of the period. The daylight saving transition hour simply gets two UTC hours or none.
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
