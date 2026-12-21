import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * C-01: the editing language is visible and labeled ("Translation language"), its code is in the column; a translation written
 * by a human has a "changed" mark and an action "Restore default" - PUT into the COLUMN's language with an empty value.
 *
 * Mutation: remove `customized.has(key)` in the table - no mark and no button (first test red); in `revertKey`
 * replace `''` with `draft`/another value - second test red; return `uiStrings.language` in the selector - first.
 */

const SlowEnvTimeout = 400_000;

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function mockFetch(): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);

    if (init?.method === 'PUT') return json({ revision: 2 });
    if (url.includes('/ui-strings/coverage')) return json({ languages: [] });
    if (url.includes('/ui-strings?')) {
      return json({
        languageCode: 'ru',
        items: [
          { key: 'a.key', reference: 'Alpha', value: 'Альфа (правка)', customized: true },
          { key: 'b.key', reference: 'Beta', value: 'Бета', customized: false },
        ],
      });
    }
    if (url.includes('/ui-strings/ru')) {
      return json({ languageCode: 'ru', revision: 1, strings: { 'a.key': 'Альфа (правка)', 'b.key': 'Бета' } });
    }
    if (url.includes('/ui-strings/')) {
      return json({ languageCode: 'en', revision: 1, strings: { 'a.key': 'Alpha', 'b.key': 'Beta' } });
    }
    if (url.includes('/api/v1/languages')) {
      return json([
        { code: 'en', nameNative: 'English', isDefault: true },
        { code: 'ru', nameNative: 'Русский', isDefault: false },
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

describe('UiStringsPage: мова редагування, «змінено», «Повернути стандартне» (C-01)', () => {
  it(
    'селектор названо мовою перекладу, у колонці — код мови, позначка «змінено» лише в зміненого рядка',
    async () => {
      mockFetch();
      show();

      await screen.findByText('a.key', {}, { timeout: SlowEnvTimeout });

      expect(screen.getByText('⟦uiStrings.translationLanguage⟧')).toBeTruthy();
      expect(screen.queryByText('⟦uiStrings.language⟧')).toBeNull();
      expect(screen.getByTestId('ui-strings-column-language').textContent).toBe('ru');

      await waitFor(() => expect(document.querySelectorAll('[data-ui-string-changed]')).toHaveLength(1), {
        timeout: SlowEnvTimeout,
      });
      expect(document.querySelectorAll('[data-action="revert-ui-string"]')).toHaveLength(1);
    },
    SlowEnvTimeout,
  );

  it(
    '«Повернути стандартне» — PUT у мову колонки з порожнім значенням',
    async () => {
      const fetchMock = mockFetch();
      show();

      await screen.findByText('a.key', {}, { timeout: SlowEnvTimeout });
      const revert = await waitFor(
        () => {
          const button = document.querySelector('[data-action="revert-ui-string"]');
          expect(button).not.toBeNull();

          return button as HTMLElement;
        },
        { timeout: SlowEnvTimeout },
      );

      fireEvent.click(revert);

      await waitFor(
        () => {
          const put = fetchMock.mock.calls.find(([, init]) => (init as RequestInit | undefined)?.method === 'PUT');
          expect(put).toBeDefined();
          expect(String(put?.[0])).toBe('/api/v1/ui-strings/ru/a.key');
          expect(JSON.parse(String((put?.[1] as RequestInit).body))).toMatchObject({ value: '' });
        },
        { timeout: SlowEnvTimeout },
      );
    },
    SlowEnvTimeout,
  );
});
