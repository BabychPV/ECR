import { describe, it, expect, vi, afterEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage, RowsPerChunk } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * Defect: after changing "Translation language" infinite scroll is dead ("100 / 9605" and nothing more). On language change
 * `AsyncBoundary` draws a skeleton, the sentinel is unmounted; the number of keys and `shown` after the catalog arrives are the same,
 * so the observer effect was not restarted.
 * Mutation: return the sentinel to `useRef` (or remove `sentinelNode` from dependencies) - the third `expect` goes red.
 */

const SlowEnvTimeout = 60_000;
const Total = 250;

const Strings: Record<string, string> = Object.fromEntries(
  Array.from({ length: Total }, (_, i) => [`key.${String(i).padStart(3, '0')}`, `V ${i}`]),
);

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function installObserver(): () => void {
  const live = new Set<{ targets: Set<Element>; reported: Set<Element>; notify: IntersectionObserverCallback }>();

  class FakeObserver {
    private readonly entry: { targets: Set<Element>; reported: Set<Element>; notify: IntersectionObserverCallback };

    constructor(callback: IntersectionObserverCallback) {
      this.entry = { targets: new Set(), reported: new Set(), notify: callback };
      live.add(this.entry);
    }

    observe(target: Element): void {
      this.entry.targets.add(target);
    }

    unobserve(target: Element): void {
      this.entry.targets.delete(target);
    }

    disconnect(): void {
      this.entry.targets.clear();
      live.delete(this.entry);
    }

    takeRecords(): IntersectionObserverEntry[] {
      return [];
    }
  }

  vi.stubGlobal('IntersectionObserver', FakeObserver);

  return () => {
    act(() => {
      for (const entry of [...live]) {
        // the real observer is silent about a node that is no longer in the DOM
        const hits = [...entry.targets].filter((target) => target.isConnected && !entry.reported.has(target));
        if (hits.length === 0) continue;
        for (const target of hits) entry.reported.add(target);
        entry.notify(
          hits.map((target) => ({ target, isIntersecting: true }) as unknown as IntersectionObserverEntry),
          null as unknown as IntersectionObserver,
        );
      }
    });
  };
}

/** The `ru` catalog arrives with a delay that the test releases: between the language change and the data a skeleton is visible. */
function mockFetch(): { releaseRu: () => void } {
  let release: () => void = () => undefined;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/coverage')) return json({ languages: [] });
      if (url.includes('/ui-strings?')) return json({ languageCode: 'ru', items: [] });
      if (url.includes('/ui-strings/ru')) {
        await gate;

        return json({ languageCode: 'ru', revision: 1, strings: Strings });
      }
      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (url.includes('/api/v1/languages')) {
        return json([
          { code: 'en', nameNative: 'English', isDefault: true },
          { code: 'ru', nameNative: 'Русский', isDefault: false },
        ]);
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );

  return { releaseRu: release };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UiStringsPage: інфініті-скрол після зміни мови', () => {
  it(
    'змінили мову — каталог новий прийшов — маячок спостерігається й догортає порцію',
    async () => {
      const appear = installObserver();
      const { releaseRu } = mockFetch();
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

      render(
        <MantineProvider theme={testTheme}>
          <QueryClientProvider client={client}>
            <MemoryRouter initialEntries={['/admin/ui-strings']}>
              <UiStringsPage />
            </MemoryRouter>
          </QueryClientProvider>
        </MantineProvider>,
      );

      await screen.findByText('key.000', {}, { timeout: SlowEnvTimeout });

      fireEvent.click(screen.getByRole('textbox', { name: /translationLanguage/ }));
      fireEvent.click(await screen.findByRole('option', { name: 'Русский' }));

      // the `ru` catalog has not arrived yet: skeleton, no sentinel
      await waitFor(() => expect(screen.queryByTestId('ui-strings-sentinel')).toBeNull(), {
        timeout: SlowEnvTimeout,
      });

      releaseRu();
      await screen.findByText('key.000', {}, { timeout: SlowEnvTimeout });
      expect(screen.getByTestId('ui-strings-count').textContent).toBe(`${String(RowsPerChunk)} / ${String(Total)}`);

      appear();

      await waitFor(
        () =>
          expect(screen.getByTestId('ui-strings-count').textContent).toBe(
            `${String(RowsPerChunk * 2)} / ${String(Total)}`,
          ),
        { timeout: 8_000 },
      );
    },
    SlowEnvTimeout,
  );
});
