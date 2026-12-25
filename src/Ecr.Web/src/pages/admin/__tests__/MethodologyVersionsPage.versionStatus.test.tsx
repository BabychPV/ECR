import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologyVersionsPage } from '@/pages/admin/MethodologyVersionsPage';
import { statusTone } from '@/shared/ui/StatusBadge';
import { testTheme } from '@/test/render';

/**
 * The methodology version status was shown AS A SERVER CODE.
 *
 * ⛔ The list had `<Badge variant={version.isEditable ? 'light' :
 * 'filled'}>{version.status}</Badge>`. Two defects in one line:
 *
 *  1. `Draft`/`Published`/`Deprecated` reached the screen as English
 *     words from `Ecr.Domain/Enums` — a server code is not UI text and is not
 *     translated, while the product keeps three languages (`D-95`);
 *  2. the color carried `isEditable`, i.e. **"can it be edited", not the status**.
 *     An obsolete version and a draft differed not by what they are.
 *
 * ⚠ The dictionary here is shared with `TemplateVersion.Status` — this is stated directly in
 * `statusTable.version`, so `kind="version"` is not a guess.
 *
 * ⛔ The page had no test at all for this line — that is why it lived so long.
 */

const versions = [
  {
    id: 1,
    versionNumber: '1.0',
    status: 'Deprecated',
    isEditable: false,
    numericMode: 'Decimal',
    calendarMode: 'Gregorian',
    traceLevel: 'None',
    effectiveFrom: '2026-01-01',
    effectiveTo: null,
    publishedAt: null,
    engine: 'Script',
  },
  {
    id: 2,
    versionNumber: '2.0',
    status: 'Draft',
    isEditable: true,
    numericMode: 'Decimal',
    calendarMode: 'Gregorian',
    traceLevel: 'None',
    effectiveFrom: '2026-02-01',
    effectiveTo: null,
    publishedAt: null,
    engine: 'Script',
  },
];

function respond(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      /*
       * ⛔ The order and form of the checks here are not style but a requirement, and I have already
       * stumbled on it: the first edition of the stub started with
       * `url.includes('/api/v1/me')`, and `/api/v1/methodologies/5/versions`
       * CONTAINS THIS SUBSTRING — `/api/v1/me` is a prefix of `/api/v1/methodologies`.
       * The versions request received the user profile, `versions.data` became
       * an object, and the page crashed with `versions.find is not a function` —
       * i.e. the test went red not for the reason it checks.
       *
       * ⚠ So `/me` is compared EXACTLY (`endsWith`), and narrower routes come
       * before broader ones.
       */
      if (path.endsWith('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: [],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (/\/methodologies\/\d+\/versions$/.test(path)) {
        return new Response(JSON.stringify(versions), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // The bindings panel asks for a summary object (not a list); the server always sends `templateVersions`.
      if (/\/methodologies\/\d+\/bindings\/summary$/.test(path)) {
        return new Response(JSON.stringify({ scriptVersion: null, total: 0, templateVersions: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // The journal of publications says of how many it is a part: an object, not a list.
      if (path.endsWith('/publications')) {
        return new Response(JSON.stringify({ items: [], part: null }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // The publication journal is an object too. With `[]` its panel threw on `items.length` whenever it loaded before the
      // assertions (it is behind `import()`), the whole page went to the error boundary and the test waited out its limit.
      if (/\/methodologies\/\d+\/publications$/.test(path)) {
        return new Response(JSON.stringify({ items: [] }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      // ⚠ The remaining page requests (formulas, units) are irrelevant for this assertion
      // — but the response shape must be an array, otherwise the page would crash
      // not for the reason the test checks.
      return new Response(JSON.stringify([]), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/admin/methodologies/5/versions']}>
        <QueryClientProvider client={client}>
          <Routes>
            {/* ⚠ The parameter name is exactly `id`: the page reads `params['id']`. */}
            <Route path="/admin/methodologies/:id/versions" element={<MethodologyVersionsPage />} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** ⚠ The page is heavy in jsdom: seven content panels behind `import()`. */
const SlowEnvTimeout = 120_000;

function tone(state: string): string | null {
  return (
    screen.getByTestId('script-versions').querySelector(`[data-status-state="${state}"]`)?.getAttribute('data-status-tone') ??
    null
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyVersionsPage: статус версії — з набору, не кодом сервера', () => {
  it(
    'кожна версія має позначку з розпізнаним станом, а код сервера не видно',
    async () => {
      respond();
      show();

      await screen.findByText('1.0', {}, { timeout: SlowEnvTimeout });

      /*
       * ⛔ `data-status-state` is set by `StatusBadge` — i.e. the state went through
       * the set's table and was not printed as a string. The mutation "return
       * `<Badge>{version.status}</Badge>`" leaves this list empty.
       */
      // ✎ 24.11: the working versions table (scripts); the current version card draws the same badge separately.
      const states = [...screen.getByTestId('script-versions').querySelectorAll('[data-status-state]')].map((node) =>
        node.getAttribute('data-status-state'),
      );

      expect(states).toEqual(['Deprecated', 'Draft']);

      /*
       * ⚠ And the label: without a loaded catalog `t()` honestly returns the marked
       * key, so the bare word `Deprecated` cannot be on the screen.
       */
      expect(screen.queryAllByText('Deprecated')).toHaveLength(0);
      expect(document.body.textContent ?? '').toContain('status.version.Deprecated');
    },
    SlowEnvTimeout,
  );

  it(
    'застаріла версія відрізняється від чернетки ТОНОМ, а не лише словом',
    async () => {
      /*
       * ⛔ This is exactly what was broken. The badge `variant` carried `isEditable`, i.e.
       * a draft and an obsolete version differed by "can it be edited", not by
       * what they are.
       *
       * ⚠ Tones are checked against THE SAME source that the rest of the app draws from, and
       * not against the literals `'muted'`/`'neutral'`: a literal would stay green even
       * when the page draws with its own table that happened to match.
       */
      respond();
      show();

      await screen.findByText('1.0', {}, { timeout: SlowEnvTimeout });

      expect(tone('Deprecated')).toBe(statusTone('version', 'Deprecated'));
      expect(tone('Draft')).toBe(statusTone('version', 'Draft'));
      expect(tone('Deprecated')).not.toBe(tone('Draft'));
    },
    SlowEnvTimeout,
  );
});
