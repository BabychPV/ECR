import type { ReactElement } from 'react';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { MethodologyVersionsPage } from '@/pages/admin/MethodologyVersionsPage';
import { formatDate } from '@/shared/format';
import { testTheme } from '@/test/render';

/**
 * `UI-07`: the effective date of a methodology version is readable on screen,
 * exact in the markup.
 *
 * ⛔ Why separately from `shared/ui/__tests__/Timestamp.test.tsx`. That one proves
 * the COMPONENT's behaviour and stays green if no page ever
 * calls it — exactly in this state the `shared/format` module lived the whole time
 * (written, tested, without a single consumer, seventeen places printed
 * the raw ISO). Here a different assertion is checked: a specific screen shows
 * the moment through the suite.
 *
 * ⚠ Both halves are mandatory, and each alone is empty:
 *   • mere equality with `formatDate(...)` would stay green on
 *     a formatter that returns its input;
 *   • mere «the text does not equal the input» would stay green on anything
 *     that corrupted the value.
 *
 * ⚠ The expected text is taken from `shared/format`, NOT written as a literal:
 * a literal would be a check of the ICU version in Node and would go red from an environment
 * update without anything being broken.
 */

/*
 * ⛔ The version content panels are disabled here — the same technique as in
 * `MethodologyVersionsPage.publish.test.tsx`. The subject of this suite is one
 * column of the versions table; with live panels seven foreign
 * requests would be mixed in, and a failure would read as a date defect.
 */
vi.mock('@/features/methodologies/MethodologyContentPanels', () => ({
  MethodologyBindingsPanel: () => null,
  MethodologyModesForm: () => null,
}));
// ✎ 24.11: methodology panels are always on the page; the network stub returns `null` for their addresses — they are disabled too.
vi.mock('@/features/methodologies/MethodologyPublicationsPanel', () => ({ MethodologyPublicationsPanel: () => null }));
vi.mock('@/features/methodologies/TraceStepsPanel', () => ({ MethodologyTraceStepsPanel: () => null }));

const Session = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Calculation.View'],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

/** The effective date of a published version is a calendar date (`Format: date`). */
const EffectiveFrom = '2026-03-01';

/** Configurator version (`MethodologyDraftVersionDto`). */
const PublishedDraftVersion = {
  id: 10,
  versionNumber: '1.0',
  status: 'Published',
  isEditable: false,
  effectiveFrom: EffectiveFrom,
  numericMode: 'Strict',
  calendarMode: 'Actual',
  traceLevel: 'Off',
  createdByUserId: 1,
  level: 'Configuration',
  engine: 'Script',
};

/** Draft: there is NO effective date yet — this is not «indefinite», it is «nothing to show». */
const DraftVersion = {
  ...PublishedDraftVersion,
  id: 11,
  versionNumber: '1.1',
  status: 'Draft',
  isEditable: true,
  effectiveFrom: null,
};

/**
 * Network stub.
 *
 * ⚠ `endsWith('/api/v1/me')`, not `includes`: `/api/v1/methodologies` contains
 * the substring `/api/v1/me` (the first letters «me»thodologies) — the same trap as
 * already described in `MethodologyVersionsPage.publish.test.tsx`.
 *
 * ⚠ Response shapes are checked against the page calls, not guessed:
 * `MethodologiesPage` reads `apiFetch<MethodologyDto[]>('/api/v1/methodologies')`
 * — an ARRAY, not `{ items: [...] }`; `methodologyVersions()` — also an array.
 */
function respond(routes: readonly (readonly [string, unknown])[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });

      if (url.endsWith('/api/v1/me')) return json(Session);

      for (const [needle, body] of routes) {
        if (url.includes(needle)) return json(body);
      }

      return json(null);
    }),
  );
}

function show(node: ReactElement, path: string, url: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[url]}>
          <Routes>
            <Route path={path} element={node} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** The `<time>` node with exactly this `dateTime`. */
function timeNode(iso: string): HTMLElement | null {
  return document.querySelector(`time[datetime="${iso}"]`);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('MethodologyVersionsPage: дата набуття чинності версії', () => {
  it(
    'читабельна на екрані, точна в розмітці — і без вигаданої години',
    async () => {
      respond([
        ['/api/v1/methodologies/1/versions', [PublishedDraftVersion, DraftVersion]],
        ['/api/v1/methodologies/1/trace-steps', { traceSteps: false }],
        ['/api/v1/units', []],
      ]);
      show(
        <MethodologyVersionsPage />,
        '/admin/methodologies/:id/versions',
        '/admin/methodologies/1/versions',
      );

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      const node = timeNode(EffectiveFrom);

      expect(node, 'дата чинності не пройшла через набір').not.toBeNull();
      expect(node?.textContent).toBe(formatDate(EffectiveFrom));

      // ⛔ Second half: the exact value did not go anywhere — it is in `dateTime`.
      expect(node?.getAttribute('title')).toBe(EffectiveFrom);

      // ⛔ First half: the visible text does NOT equal the raw input.
      expect(node?.textContent).not.toBe(EffectiveFrom);

      /*
       * ⚠ `dateOnly`: a calendar date has no hour at all, and assigning it
       * «12:00 AM» would show precision the data does not have.
       */
      expect(node?.textContent).not.toMatch(/\d{1,2}:\d{2}/);
    },
    SlowEnvTimeout,
  );

  it(
    'чернетка без дати чинності — видиме тире, а не «безстроково» і не порожня комірка',
    async () => {
      respond([
        ['/api/v1/methodologies/1/versions', [DraftVersion]],
        ['/api/v1/methodologies/1/trace-steps', { traceSteps: false }],
        ['/api/v1/units', []],
      ]);
      show(
        <MethodologyVersionsPage />,
        '/admin/methodologies/:id/versions',
        '/admin/methodologies/1/versions',
      );

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      /*
       * ⚠ Here the `Timestamp` default is appropriate, unlike the constant's action window:
       * `effectiveFrom: null` in `MethodologyDraftVersionDto` means «draft,
       * not yet published» — there really is no value.
       */
      expect(document.querySelector('[data-timestamp="none"]')?.textContent).toBe('—');
      expect(document.querySelector('time')).toBeNull();
    },
    SlowEnvTimeout,
  );
});

describe('MethodologiesPage: дата чинності в бейджі версії', () => {
  const methodology = {
    id: 1,
    code: 'M1',
    group: null,
    nameL10n: { values: { en: 'Метан' } },
    versions: [
      {
        id: 10,
        versionNumber: '1.0',
        status: 'Published',
        level: 'Configuration',
        numericMode: 'Strict',
        calendarMode: 'Actual',
        traceLevel: 'Off',
        effectiveFrom: EffectiveFrom,
        effectiveTo: null,
        // ✎ P-1124-1: the list shows only script versions (formula ones — only in the database, human decision 24.11).
        engine: 'Script',
      },
    ],
  };

  it(
    // ✎ AC-16: the effective date is internal (artificial in imported versions), it is not in the list; it stays in
    // the versions table (`MethodologyVersionsPage`), where the server uses it to pick the version for a period.
    'перелік не показує дату набуття чинності у бейджі версії',
    async () => {
      respond([['/api/v1/methodologies', [methodology]]]);
      show(<MethodologiesPage />, '/admin/methodologies', '/admin/methodologies');

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      expect(timeNode(EffectiveFrom)).toBeNull();
      expect(document.body.textContent).not.toContain(formatDate(EffectiveFrom));
      expect(document.querySelector('[data-methodology-version="10"]')?.textContent).toContain('1.0');
    },
    SlowEnvTimeout,
  );
});
