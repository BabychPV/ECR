import { useEffect, type JSX } from 'react';
import { useQueries, useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { PeriodCalendarDto } from '@/api/types';
import { Text } from '@mantine/core';
import { formatCount } from '@/shared/format';
import { siteMomentText, wholeDaysUntil } from '@/shared/siteMoment';
import { t } from '@/shared/i18n';

/** Period state as the project calendar returns it (`PeriodDto.state`). */
export type PeriodStateName = 'Scheduled' | 'Open' | 'Grace' | 'Closed';

/** The minimum from the calendar needed by period selection (UI-13). */
export interface CalendarPeriod {
  readonly periodKey: number;
  readonly state: string;
  readonly endsAt: string;
  readonly graceEndsAt: string | null;
}

/**
 * State of one `periodKey` across all loaded calendars together (UI-13).
 *
 * ⚠ The document list has several projects, and the same month can be
 * open in some and closed in others. `uniform` — true when the state is the same
 * in all; otherwise `state` is the "most open" (Open → Grace → Scheduled →
 * Closed), and `inState`/`total` give an honest "Open in 4 of 5 projects".
 */
export interface PeriodStateSummary {
  readonly state: PeriodStateName;
  readonly uniform: boolean;
  readonly inState: number;
  readonly total: number;
  /**
   * Hard close (`endsAt`, exclusive bound) — the earliest among projects in this state, for `Open` and `Grace`.
   *
   * ⛔ Not `graceEndsAt`: that is the start of grace, not the close, and the Documents label
   * diverged from Periods by a month (P2-1, RC8 acceptance No. 6; card UI-13).
   */
  readonly closesAt: string | null;
  /** Time zone of the project whose `closesAt` bound it is; the date is shown in it. */
  readonly closesZone: string;
}

const Precedence: readonly PeriodStateName[] = ['Open', 'Grace', 'Scheduled', 'Closed'];

function isStateName(value: string): value is PeriodStateName {
  return (Precedence as readonly string[]).includes(value);
}

/** Summary of states by `periodKey` from several calendars. A state the client does not know is skipped. */
export function summarizePeriodStates(
  calendars: readonly (readonly CalendarPeriod[])[],
  /** Time zone of each calendar (`PeriodCalendarDto.timeZoneId`), in the same order; without it — UTC. */
  zones: readonly string[] = [],
): ReadonlyMap<number, PeriodStateSummary> {
  const byKey = new Map<number, { period: CalendarPeriod; zone: string }[]>();

  calendars.forEach((periods, index) => {
    for (const period of periods) {
      if (!isStateName(period.state)) continue;
      const list = byKey.get(period.periodKey) ?? [];
      list.push({ period, zone: zones[index] ?? 'UTC' });
      byKey.set(period.periodKey, list);
    }
  });

  const result = new Map<number, PeriodStateSummary>();

  for (const [key, periods] of byKey) {
    const state = Precedence.find((name) => periods.some((entry) => entry.period.state === name)) ?? 'Closed';
    const inState = periods.filter((entry) => entry.period.state === state);
    const ends = inState
      .map((entry) => ({ at: entry.period.endsAt, zone: entry.zone }))
      .filter((entry) => !Number.isNaN(Date.parse(entry.at)))
      .sort((left, right) => Date.parse(left.at) - Date.parse(right.at));

    result.set(key, {
      state,
      uniform: inState.length === periods.length,
      inState: inState.length,
      total: periods.length,
      closesAt: state === 'Open' || state === 'Grace' ? (ends[0]?.at ?? null) : null,
      closesZone: ends[0]?.zone ?? 'UTC',
    });
  }

  return result;
}

/**
 * How many project calendars are in flight on the network at once (N4-08).
 *
 * ⛔ `useQueries` without a limit for 500 projects issued 500 requests at once: the server and browser (6 connections per host)
 * choked, and the first screens waited in a queue. Rows are NOT dropped (the period overview must show all
 * projects) — beyond the limit calendars simply start later, as the previous ones finish.
 */
export const MaxConcurrentCalendars = 20;

/**
 * Project calendars under key `['periods', id]` with limited concurrency (N4-08).
 *
 * ⚠ The key is shared with the periods page calendar and the period auto-selection in `DocumentsPage`: an already cached
 * calendar does not take a "slot" in the queue. Results come in the order of `projectIds`.
 */
export function useProjectCalendars(projectIds: readonly number[]): UseQueryResult<PeriodCalendarDto>[] {
  const client = useQueryClient();
  let budget = MaxConcurrentCalendars;

  return useQueries({
    queries: projectIds.map((id) => {
      const status = client.getQueryState(['periods', id])?.status;
      // A finished one (data or error) takes no slot; the rest go in turn while the budget lasts.
      const settled = status === 'success' || status === 'error';
      const allowed = settled || budget > 0;
      if (!settled) budget -= 1;

      return {
        queryKey: ['periods', id],
        queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(id)}/periods`),
        enabled: allowed,
      };
    }),
  });
}

/**
 * Fetches project calendars for `PeriodPicker` and passes the summary upward.
 *
 * ⚠ A separate component, not a hook in `PeriodPicker` itself: period selection lives
 * also where there is no `QueryClientProvider` (forms in tests, dialogs), and a query hook
 * outside it fails. Mounted only when the caller named projects.
 *
 * ⚠ The query key is the same `['periods', id]` as in the period auto-selection on
 * the document list and on the document page: the calendar is fetched once.
 *
 * ⛔ N4-06: a failure of ONE project's calendar does not hide the summary of the rest. Previously "ready" required data in all
 * calendars, so a single failure left period selection forever without states and deadlines for all projects. Now
 * the summary is over the calendars that have loaded, as soon as none is waiting for a response; a failed one is not included.
 */
export function PeriodStatesLoader({
  projectIds,
  onChange,
}: {
  projectIds: readonly number[];
  onChange: (states: ReadonlyMap<number, PeriodStateSummary> | undefined) => void;
}): JSX.Element | null {
  const calendars = useProjectCalendars(projectIds);

  const loaded = calendars.filter((calendar) => calendar.data !== undefined);
  const ready = loaded.length > 0 && calendars.every((calendar) => calendar.status !== 'pending');
  // ⚠ The dependency is a fingerprint of the data, not the `useQueries` array (it is new every time).
  const stamp = ready ? loaded.map((calendar) => calendar.dataUpdatedAt).join(',') : '';

  useEffect(() => {
    onChange(
      ready
        ? summarizePeriodStates(
            loaded.map((calendar) => calendar.data?.periods ?? []),
            loaded.map((calendar) => calendar.data?.timeZoneId ?? 'UTC'),
          )
        : undefined,
    );
    // ⚠ Only `stamp`: it fully describes `loaded`, and `onChange` is a state setter.
  }, [stamp]);

  return null;
}

/** State name in the interface language — the same strings as in the period `StatusBadge`. */
export function periodStateLabel(state: PeriodStateName): string {
  return state === 'Open'
    ? t('status.period.Open')
    : state === 'Grace'
      ? t('status.period.Grace')
      : state === 'Scheduled'
        ? t('status.period.Scheduled')
        : t('status.period.Closed');
}

/**
 * State for a person: "Open" or, when projects diverge, "Open in 4 of 5
 * projects" (UI-13: judgment about a list of several projects).
 */
export function periodStateText(summary: PeriodStateSummary): string {
  const label = periodStateLabel(summary.state);

  return summary.uniform
    ? label
    : t('period.stateInProjects', { state: label, count: summary.inState, total: summary.total });
}

/** State badge (mockup: Open — circle, Grace and "not yet open" — clock, Closed — lock). */
export function PeriodStateIcon({ state }: { state: PeriodStateName }): JSX.Element {
  return (
    <svg width={12} height={12} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} aria-hidden="true">
      {state === 'Open' ? (
        <circle cx={12} cy={12} r={8} />
      ) : state === 'Closed' ? (
        <>
          <rect x={5} y={11} width={14} height={10} rx={2} />
          <path d="M8 11V7a4 4 0 0 1 8 0v4" />
        </>
      ) : (
        <>
          <circle cx={12} cy={12} r={9} />
          <path d="M12 7v5l3 2" />
        </>
      )}
    </svg>
  );
}

/** State chip inside the control (mockup `.period-state`): "○ Open". */
export function PeriodStateChip({ summary }: { summary: PeriodStateSummary }): JSX.Element {
  return (
    <span
      className="ecr-period-state"
      data-tone={summary.state === 'Grace' ? 'warning' : undefined}
      data-testid="period-state"
    >
      <PeriodStateIcon state={summary.state} />
      {periodStateLabel(summary.state)}
    </span>
  );
}

/**
 * "Open · closes in 12 days · 30 Sep 2026" (mockup `10-docs-list-light.png`).
 * Only for an open or grace period and only with a date in the future.
 *
 * ⚠ The date and number of days follow the same rules as on Periods (`wholeDaysUntil`,
 * `siteMomentText` with `inclusiveEnd`): the last day in the site's time zone, full
 * days until the hard close (P2-1).
 */
export function deadlineText(summary: PeriodStateSummary, now: number = Date.now()): string | null {
  if (summary.closesAt === null) return null;

  const at = Date.parse(summary.closesAt);
  if (Number.isNaN(at) || at <= now) return null;

  const days = wholeDaysUntil(summary.closesAt, now) ?? 0;

  return [
    periodStateText(summary),
    days === 0 ? t('periods.tile.closesToday') : formatCount(days, 'period.closesIn'),
    siteMomentText(summary.closesAt, summary.closesZone, true, true) ?? summary.closesAt,
  ].join(' · ');
}

/** Label next to the control; without a close date — nothing (`D15-06`). */
export function PeriodDeadline({ summary }: { summary: PeriodStateSummary }): JSX.Element | null {
  const text = deadlineText(summary);

  return text === null ? null : (
    <Text size="sm" c="dimmed" data-testid="period-deadline">
      {text}
    </Text>
  );
}
