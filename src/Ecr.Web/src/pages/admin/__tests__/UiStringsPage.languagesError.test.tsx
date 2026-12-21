import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * Directive D15 §0, rule L10 - the same class as #444/#446/#449/#451/#452,
 * #454/#455/#456.
 *
 * ⛔ The language list was built via `?? []`, so a failure of `GET /api/v1/languages`
 * gave an empty `Select` - "there are no languages in the system". On the screen where people
 * TRANSLATE, this is the worst possible claim: the human cannot pick the target
 * language and does not know why.
 *
 * ⚠ The rest of the page does NOT suffer from this, and that matters for the card's boundaries: the table
 * is held by `AsyncBoundary`, which already handles `catalog.error ?? reference.error
 * ?? (onlyMissing ? missing.error : null)` - i.e. a failure of the catalog, the reference
 * or the missing list is already shown as a cause, not as an empty table.
 */

const SlowEnvTimeout = 400_000;

const English = { 'a.key': 'Alpha', 'b.key': 'Beta' };
const Russian = { 'a.key': 'Альфа', 'b.key': 'Beta' };

/** ⚠ Without `messageKey` the detail does not reach the screen (language decision). */
const Refusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'перелік мов прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-lang-1',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
    },
  });
}

function mockFetch(languagesFail: boolean): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/languages')) {
        return languagesFail
          ? json(Refusal, 500)
          : json([
              { code: 'en', nameNative: 'English' },
              { code: 'ru', nameNative: 'Русский' },
            ]);
      }

      if (url.includes('/ui-strings/coverage')) {
        return json({ languages: [{ languageCode: 'ru', total: 2, translated: 1, missing: 1 }] });
      }

      if (url.includes('/ui-strings?')) {
        return json({ languageCode: 'ru', items: [{ key: 'b.key', reference: 'Beta', value: null }] });
      }

      if (url.includes('/ui-strings/ru')) {
        return json({ languageCode: 'ru', revision: 1, strings: Russian });
      }

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: English });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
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

describe('UiStringsPage: відмова переліку мов ≠ «мов немає»', () => {
  it(
    'мови не приїхали — причина з кодом, порожнього переліку НЕМАЄ, а редактор лишається робочим',
    async () => {
      mockFetch(true);
      show();

      /*
       * ⚠ The ceiling here is NOT `SlowEnvTimeout`: the banner is either there right after the failure or
       * not there at all. With 400 s the "remove the banner" mutation waited a full
       * 6.6 minutes before going red - a check that fails for so long
       * costs more than it helps.
       */
      const alert = await waitFor(() => screen.getByRole('alert'), { timeout: 30_000 });

      expect(alert.textContent ?? '').toContain('перелік мов прочитати не вдалося');
      expect(alert.textContent ?? '').toContain('ECR-SYS-0500');
      expect(screen.queryByRole('textbox', { name: /uiStrings\.language/ })).toBeNull();

      /*
       * ⚠ The assertion about the editor - AFTER the failure arrives: otherwise it would be
       * green even on code that hides the whole page (lesson from #446). The language
       * is taken from the address, so without the list the page still translates `ru`.
       */
      expect(await screen.findByText('Альфа', {}, { timeout: SlowEnvTimeout })).toBeDefined();
    },
    SlowEnvTimeout,
  );

  it(
    'мови приїхали — перелік на місці й доступний, банера немає',
    async () => {
      mockFetch(false);
      show();

      // ⚠ Wait exactly for the AVAILABLE field: while the list is in flight it is
      // deliberately disabled.
      await waitFor(
        () => {
          const select = screen.getByRole('textbox', { name: /uiStrings\.translationLanguage/ });
          expect((select as HTMLInputElement).disabled).toBe(false);
        },
        { timeout: SlowEnvTimeout },
      );

      expect(screen.queryByRole('alert')).toBeNull();
    },
    SlowEnvTimeout,
  );
});
