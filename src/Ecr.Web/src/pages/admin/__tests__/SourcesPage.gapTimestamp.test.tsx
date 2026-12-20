import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { formatDate, formatDateTime } from '@/shared/format';
import { testTheme } from '@/test/render';

/**
 * `UI-07`: the gap start is readable on screen, exact in the markup.
 *
 * ⛔ Why separate from `shared/ui/__tests__/Timestamp.test.tsx`. That one proves
 * the behaviour of the COMPONENT and would stay green if this page were not changed
 * at all. Here is a different claim: that the «gap» column shows the moment through
 * the component, and does not print the raw ISO into the badge.
 *
 * ⚠ Both halves are required and empty on their own: equality with
 * `formatDateTime(...)` alone would stay green on a formatter that returns
 * its input; «text is not equal to the input» alone — on anything that broke
 * the value.
 *
 * ⚠ The expected text comes from `shared/format`, rather than being written as a literal:
 * a literal would check the ICU version in Node and would go red from an environment
 * update without anything being broken.
 */

const Gap = '2026-09-04T02:17:43.271Z';

const Session = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

/*
 * ⚠ Two sources, not one: the second has continuous coverage (`oldestGap: null`).
 * Without it the test could not tell «the moment went through the component» from «the
 * WHOLE column went through it, including the empty one».
 */
const sources = [
  {
    id: 1,
    code: 'FLD-1',
    displayName: 'Field weather feed',
    entityPath: null,
    isActive: true,
    lastRun: null,
    oldestGap: Gap,
    transport: 'Rest',
  },
  {
    id: 2,
    code: 'FLD-2',
    displayName: 'Stack analyzer',
    entityPath: null,
    isActive: true,
    lastRun: null,
    oldestGap: null,
    transport: 'Rest',
  },
];

/**
 * Stub of the sources list.
 *
 * ⚠ `SourcesPage` reads `apiFetch<SourceEntityStatus[]>` — an ARRAY, not
 * `{ items: [...] }`. A mistake here gives no readable failure: the page fails
 * on `all.length`, the table does not appear, and the test dies by timeout
 * «for entirely the wrong reason».
 *
 * ⚠ `/api/v1/me` is matched with `endsWith`, not `includes`: the substring `/api/v1/me`
 * is contained in both `/api/v1/methodologies` and `/api/v1/me...` — any such
 * address would get the profile instead of its own data.
 */
function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://localhost').pathname;

      if (url.endsWith('/api/v1/me')) {
        return new Response(JSON.stringify(Session), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.endsWith('/api/v1/data-sources')) {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.endsWith('/api/v1/sources')) {
        return new Response(JSON.stringify(sources), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <SourcesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('SourcesPage: початок найстарішої прогалини', () => {
  it(
    'читабельний на екрані, точний у розмітці',
    async () => {
      respond();
      show();

      await screen.findByText('Field weather feed', {}, { timeout: SlowEnvTimeout });

      const node = document.querySelector(`time[datetime="${Gap}"]`);

      expect(node, 'момент не пройшов через набір').not.toBeNull();

      // ⛔ Second half: the exact value was NOT lost — it is the same as what the
      // server returned, and it is visible in the DOM without hovering.
      expect(node?.getAttribute('datetime')).toBe(Gap);
      expect(node?.getAttribute('title')).toBe(Gap);

      // ⛔ First half: the eye no longer sees the raw ISO.
      expect(node?.textContent).toBe(formatDateTime(Gap));
      expect(node?.textContent).not.toBe(Gap);
      expect(node?.textContent).not.toMatch(/T\d{2}:\d{2}/);
    },
    SlowEnvTimeout,
  );

  it(
    'із годиною, але без секунд',
    async () => {
      respond();
      show();

      await screen.findByText('Field weather feed', {}, { timeout: SlowEnvTimeout });

      const shown = document.querySelector(`time[datetime="${Gap}"]`)?.textContent ?? '';

      /*
       * ⛔ The hour is NEEDED. The cell answers «from which moment there is no
       * data», and the action following that answer is collection for the window. A gap is looked for
       * 45 days back, so the freshest one starts today: without the hour
       * it would read as «the whole day is empty». This is not `PeriodsPage`, where the
       * boundary answers «which month is this».
       */
      expect(shown, 'година зникла — клітинка стала `dateOnly`').toMatch(/\d{1,2}:\d{2}/);
      expect(shown).not.toBe(formatDate(Gap));

      /*
       * ⛔ And seconds are NOT needed, even though the neighbouring «gap» in `MappingGaps` has
       * them. There it is a COLUMN of adjacent telemetry stamps that differ from each other
       * by a second; here it is one value per source, and the question is measured in hours
       * and days. The stamp has `.271` — if `precise` were turned on, the seconds would be
       * visible, and this line would go red.
       */
      expect(shown, 'секунди на екрані — це увімкнений `precise`').not.toMatch(/\d{1,2}:\d{2}:\d{2}/);
    },
    SlowEnvTimeout,
  );

  it(
    'суцільне покриття лишається прочерком, а не проходить через набір',
    async () => {
      respond();
      show();

      await screen.findByText('Stack analyzer', {}, { timeout: SlowEnvTimeout });

      /*
       * ⛔ `oldestGap: null` is GOOD news, and its own branch was deliberately
       * kept for it: the `fallback` of `Timestamp` itself would draw a dash
       * inside the very same red badge that marks a gap,
       * i.e. it would lie with colour. Exactly one component node on the page
       * proves that the second source did not go through it.
       */
      expect(document.querySelectorAll('[data-timestamp]')).toHaveLength(1);
      expect(screen.getByText('—')).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'бейдж не переводить дату у верхній регістр («AUG 17…») — той самий вигляд, що й скрізь',
    async () => {
      respond();
      show();

      await screen.findByText('Field weather feed', {}, { timeout: SlowEnvTimeout });

      // ⛔ P3 of the live pass: Mantine `Badge` has `text-transform: uppercase` by default,
      // and the moment in it read as «AUG 17, 2026» — not the way `formatDateTime` does elsewhere.
      const badge = document.querySelector(`time[datetime="${Gap}"]`)?.closest('.mantine-Badge-root');

      expect(badge, 'момент не в бейджі').not.toBeNull();
      expect((badge as HTMLElement).style.textTransform).toBe('none');
    },
    SlowEnvTimeout,
  );
});
