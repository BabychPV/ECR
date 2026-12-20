import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * `BE-13`: coverage counters above the table and the "missing only" toggle.
 *
 * ⚠ The catalog here is built so that the client guess "value equals the
 * original -> not translated" would be WRONG: `c.ok` in Russian is also "OK", and this
 * is a real translation. Only `b.key` is actually missing, and only the server
 * knows that.
 */

const SlowEnvTimeout = 400_000;

const English = { 'a.key': 'Alpha', 'b.key': 'Beta', 'c.ok': 'OK' };
const Russian = { 'a.key': 'Альфа', 'b.key': 'Beta', 'c.ok': 'OK' };

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function mockFetch(): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);

    if (url.includes('/ui-strings/coverage')) {
      return json({
        languages: [
          { languageCode: 'en', total: 3, translated: 3, missing: 0 },
          { languageCode: 'ru', total: 3, translated: 2, missing: 1 },
        ],
      });
    }

    if (url.includes('/ui-strings?')) {
      return json({
        languageCode: 'ru',
        items: [{ key: 'b.key', reference: 'Beta', value: null }],
      });
    }

    if (url.includes('/ui-strings/ru')) {
      return json({ languageCode: 'ru', revision: 1, strings: Russian });
    }

    if (url.includes('/ui-strings/')) {
      return json({ languageCode: 'en', revision: 1, strings: English });
    }

    if (url.includes('/api/v1/languages')) {
      return json([
        { code: 'en', nameNative: 'English' },
        { code: 'ru', nameNative: 'Русский' },
      ]);
    }

    throw new Error(`неочікуваний запит у тесті: ${url}`);
  });

  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/ui-strings?lang=ru']}>
          <UiStringsPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UiStringsPage: покриття перекладу і «лише відсутні»', () => {
  it(
    'над таблицею — лічильник на кожну мову, з числами сервера',
    async () => {
      mockFetch();
      show();

      const coverage = await screen.findByTestId('ui-strings-coverage', {}, { timeout: SlowEnvTimeout });

      // ⚠ The interface catalog is not brought up in the test, so `t()` returns the
      // marked key TOGETHER with the parameters - and those are what we read.
      expect(coverage.children).toHaveLength(2);
      expect(coverage.textContent).toContain('language=ru, translated=2, total=3, missing=1');
    },
    SlowEnvTimeout,
  );

  // ✎ C-11 (P-1206-FULL-UI-PASS): while coverage is in flight - an empty row of the same height is in its place, and the table does not
  // shift down when it arrives. Mutation (local): remove the placeholder - `ui-strings-coverage-pending` is absent.
  it(
    'C-11: місце рядка покриття зарезервоване, поки запит у дорозі',
    async () => {
      const gate: { release?: () => void } = {};
      const answer = mockFetch() as unknown as (input: RequestInfo | URL) => Promise<Response>;
      vi.stubGlobal(
        'fetch',
        vi.fn(async (input: RequestInfo | URL) => {
          if (String(input).includes('/ui-strings/coverage')) await new Promise<void>((resolve) => (gate.release = resolve));
          return answer(input);
        }),
      );
      show();

      const pending = await screen.findByTestId('ui-strings-coverage-pending', {}, { timeout: SlowEnvTimeout });
      expect(pending.style.minHeight).toBe('calc(var(--mantine-line-height-xs) * var(--mantine-font-size-xs))');
      expect(screen.queryByTestId('ui-strings-coverage')).toBeNull();

      gate.release?.();
      await screen.findByTestId('ui-strings-coverage', {}, { timeout: SlowEnvTimeout });
      expect(screen.queryByTestId('ui-strings-coverage-pending')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    '«лише відсутні» питає сервер і лишає рівно те, що він назвав',
    async () => {
      const fetchMock = mockFetch();
      show();

      await screen.findByText('a.key', {}, { timeout: SlowEnvTimeout });
      expect(screen.getByText('c.ok')).toBeTruthy();

      fireEvent.click(screen.getByLabelText(/uiStrings\.missingOnly/));

      // ⚠ Between the click and the server response there is no table at all (skeleton), so
      // we wait exactly for the row to appear, not for a neighbor to disappear.
      await screen.findByText('b.key', {}, { timeout: SlowEnvTimeout });
      expect(screen.queryByText('a.key')).toBeNull();

      // ⛔ Mutation proof: replace `missingKeys.has(key)` with the client
      // guess `strings[key] === original[key]` - `c.ok` stays in the table.
      expect(screen.queryByText('c.ok')).toBeNull();
      expect(screen.getByTestId('ui-strings-count').textContent).toBe('1 / 1');

      const asked = fetchMock.mock.calls.map(([input]) => String(input));
      expect(asked.some((url) => url.includes('/api/v1/ui-strings?lang=ru&missingOnly=true'))).toBe(true);
    },
    SlowEnvTimeout,
  );
});
