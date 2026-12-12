import { describe, it, expect, vi, afterEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage, RowsPerChunk } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * Дефект: після зміни «Translation language» інфініті-скрол мертвий («100 / 9605» і далі нічого). На зміні мови
 * `AsyncBoundary` малює скелет, маячок розмонтовано; кількість ключів і `shown` після приходу каталогу ті самі,
 * тож ефект спостерігача не перезапускався.
 * Мутація: поверни маячок у `useRef` (або прибери `sentinelNode` із залежностей) — третій `expect` почервоніє.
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
        // справжній спостерігач мовчить про вузол, якого вже немає в DOM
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

/** Каталог `ru` приходить із затримкою, яку відпускає тест: між зміною мови й даними видно скелет. */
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

      // каталог `ru` ще не прийшов: скелет, маячка немає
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
