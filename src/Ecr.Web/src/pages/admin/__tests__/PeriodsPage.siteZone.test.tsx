import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { PeriodsPage, lockMomentOf, periodCaption, siteMomentText } from '@/pages/admin/PeriodsPage';
import { testTheme } from '@/test/render';
import { openPeriodDetails } from './periodDetailsOpen';

/**
 * `X-34`/`F-20`: the period dates on `/admin/periods` were shown in the BROWSER's
 * time zone: project 202601 on `Asia/Aqtau` as "Dec 31, 2025 — Mar 16, 2026",
 * "Grace until: Feb 14, 9:00 PM" while the real value is 15.02 00:00 +05, and the quarter
 * 202504 — «April 2025».
 *
 * ⚠ The project time zone in the test is `Pacific/Kiritimati` (+14:00): midnight there is the
 * PREVIOUS day in any time zone of the machine the tests run on (UTC, Kyiv,
 * Aqtau). So the mutation "format without `timeZone`" gives a different day in EVERY
 * environment, not only in a "convenient" one.
 */

const Zone = 'Pacific/Kiritimati';

function calendarOf(periodKind: 'Monthly' | 'Quarterly') {
  return {
    projectId: 7,
    periodKind,
    currentPeriodMode: 'Auto' as const,
    timeZoneId: Zone,
    policy: { id: 1, code: 'ECR-Standard', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
    periods: [
      {
        id: 1,
        periodKey: periodKind === 'Monthly' ? 202601 : 202504,
        year: periodKind === 'Monthly' ? 2026 : 2025,
        sequence: periodKind === 'Monthly' ? 1 : 4,
        // Site moments as the server returns them (`ToSite`, with an offset).
        startsAt: '2026-01-01T00:00:00+14:00',
        endsAt: '2026-03-17T00:00:00+14:00',
        state: 'Open',
        graceEndsAt: '2026-02-15T00:00:00+14:00',
        reopenedUntil: null,
        isCurrent: false,
      },
    ],
  };
}

function mockFetch(periodKind: 'Monthly' | 'Quarterly'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

      if (url.includes('/periods')) return json(calendarOf(periodKind));
      if (url.includes('/api/v1/projects')) {
        return json({
          items: [{ id: 7, code: 'PRJ-7', status: 'Active', periodKind, periodCount: 1, currentPeriodId: null, timeZoneId: Zone }],
          nextCursor: null,
          totalCount: 1,
        });
      }

      return json(null);
    }),
  );
}

function show(): void {
  openPeriodDetails();
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/admin/periods?projectId=7']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <PeriodsPage projectId={7} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** Text without ICU non-breaking spaces (`Intl` puts U+202F before AM/PM). */
const norm = (text: string | null | undefined): string => (text ?? '').replace(/[  ]/g, ' ');

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('PeriodsPage: межі періодів — у поясі майданчика і підписані чесно', () => {
  it('Period clarity: одна дата «Locks on» — мить блокування в поясі проєкту', { timeout: 60_000 }, async () => {
    mockFetch('Monthly');
    show();

    const times = await screen.findAllByText((_, el) => el?.tagName === 'TIME', {}, { timeout: 20_000 });
    const shown = times.map((el) => norm(el.textContent));

    // ✎ Period clarity: the row has ONE date — neither the start nor "Grace until".
    expect(shown).toHaveLength(1);

    // ⛔ The mutation "format in the browser time zone" (the old `<Timestamp>`) gives a different day in any machine time zone;
    // the lock is midnight of 17.03 at the site.
    expect(shown[0]).toBe('Mar 17, 2026, 12:00 AM');

    // The exact server moment is in the markup, unchanged.
    expect(times[0]?.getAttribute('dateTime')).toBe('2026-03-17T00:00:00+14:00');
  });

  it('lockMomentOf: перевідкритий місяць блокується за строком перевідкриття, закритий — за календарем', () => {
    const base = { endsAt: '2026-03-17T00:00:00+14:00' };
    expect(lockMomentOf({ ...base, state: 'Open', reopenedUntil: null })).toBe(base.endsAt);
    expect(lockMomentOf({ ...base, state: 'Open', reopenedUntil: '2026-05-01T00:00:00+14:00' })).toBe(
      '2026-05-01T00:00:00+14:00',
    );
    expect(lockMomentOf({ ...base, state: 'Closed', reopenedUntil: '2026-05-01T00:00:00+14:00' })).toBe(base.endsAt);
  });

  it('квартальний проєкт: 202504 — четвертий квартал 2025, а не «April 2025»', { timeout: 60_000 }, async () => {
    mockFetch('Quarterly');
    show();

    const caption = await screen.findByText(
      (_, el) => el?.hasAttribute('data-period-caption') === true,
      {},
      { timeout: 20_000 },
    );

    expect(caption.textContent).toBe('⟦periods.quarterOf (quarter=4, year=2025)⟧');
    expect(caption.textContent).not.toContain('April');
  });

  it('місячний підпис — назва місяця, незалежно від поясу машини', () => {
    expect(periodCaption(2026, 1, 'Monthly')).toBe('January 2026');
    expect(periodCaption(2026, 12, 'Monthly')).toBe('December 2026');
    expect(periodCaption(2026, 1, 'Yearly')).toBe('2026');
  });
});

describe('siteMomentText: настінний час — за зсувом, який порахував сервер', () => {
  it('база поясів браузера й сервера розходиться — межа однаково 1 січня', () => {
    /*
     * ⛔ Measured live: `Asia/Almaty` in fresh ICU is +05:00, in the time zone database of a
     * Windows server without the 2024 update (F-4) it is +06:00. The strings below are
     * the server RESPONSE STRINGS, not a dependency of the test on this
     * machine's time zone database: they are the same everywhere. The mutation "format via `Intl` in the
     * project time zone" gives "Dec 31, 2024" here.
     */
    expect(siteMomentText('2025-01-01T00:00:00+06:00', 'Asia/Almaty', true)).toBe('Jan 1, 2025');
    expect(siteMomentText('2025-05-15T00:00:00+06:00', 'Asia/Almaty', true, true)).toBe('May 14, 2025');
    expect(norm(siteMomentText('2025-04-15T00:00:00+06:00', 'Asia/Almaty'))).toBe('Apr 15, 2025, 12:00 AM');
  });

  it('без зсуву в рядку — пояс проєкту; нерозібране — null', () => {
    expect(siteMomentText('2026-01-01T00:00:00Z', 'Pacific/Kiritimati', true)).toBe('Jan 1, 2026');
    expect(siteMomentText('не дата', 'UTC')).toBeNull();
  });
});
