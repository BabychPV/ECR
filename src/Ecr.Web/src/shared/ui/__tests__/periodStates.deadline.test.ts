import { createElement, type ReactElement } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { periodNote } from '@/features/projects/PeriodsOverview';
import { siteMomentText } from '@/shared/siteMoment';
import {
  MaxConcurrentCalendars,
  PeriodStatesLoader,
  deadlineText,
  summarizePeriodStates,
  type CalendarPeriod,
  type PeriodStateSummary,
} from '@/shared/ui/periodStates';

/**
 * Acceptance RC8 No. 6, P2-1: the period deadline differed between screens. Documents
 * («Open · closes in N days · date», `PeriodPicker`) took `graceEndsAt` —
 * the START of the grace period (`PeriodEnd + GraceOffsetDays`, `PeriodDto`), while Periods —
 * `endsAt`, the hard close (`PeriodEnd + HardCloseOffsetDays`): September
 * «Oct 14» versus «Nov 13». Card UI-13, acceptance 4: the label is taken from
 * `endsAt`. Here both screens give the same date and the same number of days.
 *
 * Inputs — project boundaries on `Asia/Atyrau` (+05:00) under the +14/+44 policy.
 */
const Zone = 'Asia/Atyrau';
const Now = Date.parse('2026-10-07T09:00:00+05:00');

const september: CalendarPeriod = {
  periodKey: 202609,
  state: 'Open',
  graceEndsAt: '2026-10-15T00:00:00+05:00',
  endsAt: '2026-11-14T00:00:00+05:00',
};

const october: CalendarPeriod = {
  periodKey: 202610,
  state: 'Open',
  graceEndsAt: '2026-11-15T00:00:00+05:00',
  endsAt: '2026-12-15T00:00:00+05:00',
};

function documentsDeadline(period: CalendarPeriod): string {
  const summary = summarizePeriodStates([[period]], [Zone]).get(period.periodKey);
  if (summary === undefined) throw new Error('немає зведення');

  return deadlineText(summary, Now) ?? '';
}

function periodsNote(period: CalendarPeriod): string {
  const full = {
    ...period,
    startsAt: '2026-09-01T00:00:00+05:00',
    reopenedUntil: null,
    isCurrent: true,
  };
  const calendar = { timeZoneId: Zone, policy: { openOffsetDays: 0 }, periods: [full] };

  // This is how the Periods page passes `siteDate` to `PeriodsOverview` (a date without time).
  const siteDate = (value: string, zone: string, inclusiveEnd: boolean): string | null =>
    siteMomentText(value, zone, true, inclusiveEnd);

  return periodNote(full as never, calendar as never, siteDate, Now);
}

describe('дедлайн періоду: Documents і Periods показують одне', () => {
  it('вересень: жорстке закриття — endsAt (13 листопада включно), а не початок пільги', () => {
    expect(documentsDeadline(september)).toContain('Nov 13, 2026');
    expect(periodsNote(september)).toContain('Nov 13, 2026');
  });

  it('жовтень: 14 грудня включно на обох екранах', () => {
    expect(documentsDeadline(october)).toContain('Dec 14, 2026');
    expect(periodsNote(october)).toContain('Dec 14, 2026');
  });

  it.each([september, october])('число днів збігається на обох екранах (%#)', (period) => {
    const count = (text: string): string | undefined => /count=(\d+)/.exec(text)?.[1];

    expect(count(documentsDeadline(period))).toBeDefined();
    expect(count(documentsDeadline(period))).toBe(count(periodsNote(period)));
  });

  it('вересень: 37 повних діб до 14.11 00:00 +05 (було 8 до початку пільги)', () => {
    expect(documentsDeadline(september)).toContain('count=37');
  });

  it('Grace: підпис теж за endsAt', () => {
    const grace: CalendarPeriod = { ...september, state: 'Grace' };

    expect(documentsDeadline(grace)).toContain('Nov 13, 2026');
  });

  it('проєкти розходяться: береться найраніше жорстке закриття', () => {
    const earlier: CalendarPeriod = { ...september, endsAt: '2026-11-01T00:00:00+05:00' };
    const summary = summarizePeriodStates([[september], [earlier]], [Zone, Zone]).get(202609);

    expect(summary?.closesAt).toBe(earlier.endsAt);
  });
});

/**
 * N4-06: the calendar failure of one project does not hide the state summary of the rest.
 * N4-08: project calendars are not all fired at once — no more than `MaxConcurrentCalendars` at a time.
 *
 * ⛔ Mutation proofs: restore `calendars.every((c) => c.data !== undefined)` — «one failure» fails;
 * remove `enabled: allowed` — «no more than the limit at a time» fails (both tests).
 */
const period = {
  periodKey: 202610,
  state: 'Open',
  startsAt: '2026-10-01T00:00:00+05:00',
  endsAt: '2026-12-15T00:00:00+05:00',
  graceEndsAt: '2026-11-15T00:00:00+05:00',
};

function calendarBody(projectId: number) {
  return { projectId, timeZoneId: 'Asia/Atyrau', periods: [period] };
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function projectOf(url: string): number {
  return Number(/projects\/(\d+)\/periods/.exec(url)?.[1]);
}

const clients: QueryClient[] = [];

function renderWithClient(ui: ReactElement) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  clients.push(client);
  return render(
    createElement(
      MantineProvider,
      { theme },
      createElement(QueryClientProvider, { client }, createElement(MemoryRouter, null, ui)),
    ),
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  // The query garbage collector timers (5 min) would keep the `vmThreads` context in the worker heap until the end of the run.
  for (const client of clients.splice(0)) client.clear();
});

describe('PeriodStatesLoader: збій одного календаря (N4-06)', () => {
  beforeEach(() => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const id = projectOf(String(input));
        return id === 2 ? json({ title: 'Boom', status: 500 }, 500) : json(calendarBody(id));
      }),
    );
  });

  it('зведення будується за календарями, що завантажились', async () => {
    const onChange = vi.fn<(states: ReadonlyMap<number, PeriodStateSummary> | undefined) => void>();
    renderWithClient(createElement(PeriodStatesLoader, { projectIds: [1, 2, 3], onChange }));

    await waitFor(() => {
      const last = onChange.mock.calls.at(-1)?.[0];
      expect(last).toBeDefined();
      expect(last?.get(202610)?.state).toBe('Open');
      expect(last?.get(202610)?.total).toBe(2);
    });
  });
});

describe('одночасність календарів (N4-08)', () => {
  const ProjectCount = MaxConcurrentCalendars + 6;
  let inFlight = 0;
  let maxInFlight = 0;
  let requested = new Set<number>();
  let pending: (() => void)[] = [];

  beforeEach(() => {
    inFlight = 0;
    maxInFlight = 0;
    requested = new Set();
    pending = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(
        (input: RequestInfo | URL) =>
          new Promise<Response>((resolve) => {
            const id = projectOf(String(input));
            requested.add(id);
            inFlight += 1;
            maxInFlight = Math.max(maxInFlight, inFlight);
            pending.push(() => {
              inFlight -= 1;
              resolve(json(calendarBody(id)));
            });
          }),
      ),
    );
  });

  /** Answers everything currently in flight until the calendars of all projects are received. */
  async function drainUntilAllRequested(): Promise<void> {
    for (let round = 0; round < 100 && (requested.size < ProjectCount || pending.length > 0); round += 1) {
      await waitFor(() => expect(pending.length > 0 || requested.size === ProjectCount).toBe(true));
      const batch = pending.splice(0);
      await act(async () => {
        for (const answer of batch) answer();
        await Promise.resolve();
      });
    }
  }

  it('завантажувач станів: не більше межі одночасно, але опитано всі проєкти', async () => {
    const ids = Array.from({ length: ProjectCount }, (_, index) => index + 1);
    renderWithClient(createElement(PeriodStatesLoader, { projectIds: ids, onChange: () => undefined }));

    await drainUntilAllRequested();

    expect(requested.size).toBe(ProjectCount);
    expect(maxInFlight).toBeLessThanOrEqual(MaxConcurrentCalendars);
  });
  // ✎ Projects (08.11): the «All projects» overview (`PeriodsStatStrip`) replaced the `/projects` list; it takes the calendars
  // through the same `useProjectCalendars`, whose limit is guarded by the loader check above.
});
