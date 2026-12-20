import { describe, it, expect, vi, afterEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { UiStringsPage, RowsPerChunk } from '../UiStringsPage';
import { testTheme } from '@/test/render';

/**
 * F10 (`docs/build/UI-WALKTHROUGH.md`): `/admin/ui-strings` drew the **whole**
 * catalog in one table - 1340 rows, page height 50 730 px, and no
 * total of how many there are at all.
 *
 * ⚠ Two independent assertions, and each fails separately:
 * 1. rows are drawn in PORTIONS on scroll (`RowsPerChunk`);
 * 2. the counter says "drawn / total" - i.e. it answers a question
 *    that was not on screen at all.
 *
 * ⚠ The catalog here is 250 keys: more than two portions, so both the first step
 * and the limit are visible. `alpha.*` (150) sorts before `beta.*` (100), and this is deliberate -
 * the page sorts keys by `localeCompare`, so the order in the test is known.
 */

const SlowEnvTimeout = 400_000;

const AlphaCount = 150;
const BetaCount = 100;

function pad(value: number): string {
  return String(value).padStart(3, '0');
}

/** Catalog: `alpha.000…alpha.149` and `beta.000…beta.099`. */
const Strings: Record<string, string> = Object.fromEntries([
  ...Array.from({ length: AlphaCount }, (_, i) => [`alpha.${pad(i)}`, `Alpha ${pad(i)}`]),
  ...Array.from({ length: BetaCount }, (_, i) => [`beta.${pad(i)}`, `Beta ${pad(i)}`]),
]);

const TotalKeys = AlphaCount + BetaCount;

interface ObserverProbe {
  /** Notifies all live observers that their targets are in the visible area. */
  readonly appear: () => void;
  /** Whether anyone is observing at least one element. */
  readonly watching: () => boolean;
}

/**
 * Replacement of `IntersectionObserver` controlled by the test.
 *
 * ⚠ `src/test/setup.ts` already has a stub-emptiness (jsdom lacks the class
 * itself). It NEVER reports anything - so with it the page stays
 * on the first portion. This replacement adds the only thing it lacks:
 * a controlled tick "the sentinel appeared".
 *
 * ⛔ And one property of the real observer, without which the test would prove
 * less than it seems: an event is a CHANGE of intersection state. About a target this
 * instance has already reported, it is silent until the target leaves the area and
 * enters again. The sentinel does not leave anywhere - it only moves lower - so
 * the second portion can only be given by a NEW observer. A stub that reports
 * every time would be green even on a component that does not recreate the observer.
 */
function installObserver(): ObserverProbe {
  const live = new Set<{
    targets: Set<Element>;
    reported: Set<Element>;
    notify: IntersectionObserverCallback;
  }>();

  class FakeObserver {
    private readonly targets = new Set<Element>();
    private readonly entry: {
      targets: Set<Element>;
      reported: Set<Element>;
      notify: IntersectionObserverCallback;
    };

    constructor(callback: IntersectionObserverCallback) {
      this.entry = { targets: this.targets, reported: new Set<Element>(), notify: callback };
      live.add(this.entry);
    }

    observe(target: Element): void {
      this.targets.add(target);
    }

    unobserve(target: Element): void {
      this.targets.delete(target);
    }

    disconnect(): void {
      this.targets.clear();
      live.delete(this.entry);
    }

    takeRecords(): IntersectionObserverEntry[] {
      return [];
    }
  }

  vi.stubGlobal('IntersectionObserver', FakeObserver);

  return {
    watching: () => [...live].some((entry) => entry.targets.size > 0),
    appear: () => {
      act(() => {
        for (const entry of [...live]) {
          const hits = [...entry.targets].filter((target) => !entry.reported.has(target));
          if (hits.length === 0) continue;

          for (const target of hits) entry.reported.add(target);

          entry.notify(
            hits.map(
              (target) => ({ target, isIntersecting: true }) as unknown as IntersectionObserverEntry,
            ),
            null as unknown as IntersectionObserver,
          );
        }
      });
    },
  };
}

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Strings }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/languages')) {
        return new Response(JSON.stringify([{ code: 'en', nameNative: 'English' }]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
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
        <MemoryRouter initialEntries={['/admin/ui-strings']}>
          <UiStringsPage />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Counter text "drawn / total". */
function counter(): string {
  return screen.getByTestId('ui-strings-count').textContent ?? '';
}

async function firstChunk(): Promise<void> {
  await screen.findByText('alpha.000', {}, { timeout: SlowEnvTimeout });
}

/**
 * The "Filter by key" field.
 *
 * ⚠ Not `getByRole('textbox')`: the Mantine language-choice `Select` next to it is also a
 * `textbox`, and a role search finds TWO elements. The label here is an untranslated
 * key (`⟦uiStrings.filter⟧`), because the interface catalog is deliberately not
 * brought up in this test: the same `/ui-strings/` request returns the data of the page ITSELF.
 */
function filterInput(): HTMLElement {
  return screen.getByLabelText(/uiStrings\.filter/);
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('UiStringsPage: каталог малюється порціями, а не цілком', () => {
  it(
    'перший кадр — рівно одна порція, решта каталогу не в DOM',
    async () => {
      installObserver();
      mockFetch();
      show();
      await firstChunk();

      expect(RowsPerChunk).toBe(100);

      // ⛔ Mutation proof: return `visible.map` to `keys.map` - this line
      // goes red, because all 250 keys end up in the DOM.
      expect(screen.getByText(`alpha.${pad(RowsPerChunk - 1)}`)).toBeTruthy();
      expect(screen.queryByText(`alpha.${pad(RowsPerChunk)}`)).toBeNull();
      expect(screen.queryByText('beta.000')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'лічильник називає і намальоване, і повний розмір каталогу',
    async () => {
      installObserver();
      mockFetch();
      show();
      await firstChunk();

      // ⛔ Mutation proof: remove the counter (or output `keys.length` in it) -
      // the line goes red. This number was exactly what was missing on screen:
      // "no pages and no total" (F10).
      expect(counter()).toBe(`${String(RowsPerChunk)} / ${String(TotalKeys)}`);
    },
    SlowEnvTimeout,
  );

  it(
    'маячок з’явився — домальовується наступна порція, і так до кінця',
    async () => {
      const observer = installObserver();
      mockFetch();
      show();
      await firstChunk();

      observer.appear();

      await waitFor(() =>
        expect(counter()).toBe(`${String(RowsPerChunk * 2)} / ${String(TotalKeys)}`),
      );
      expect(screen.getByText(`alpha.${pad(AlphaCount - 1)}`)).toBeTruthy();
      expect(screen.queryByText(`beta.${pad(BetaCount - 1)}`)).toBeNull();

      // ⚠ The second tick goes to the NEW observer: the previous one already
      // reported this same sentinel and would stay silent. If the component
      // stops recreating the observer, the list will get stuck at 200.
      observer.appear();

      await waitFor(() => expect(counter()).toBe(`${String(TotalKeys)} / ${String(TotalKeys)}`));
      expect(screen.getByText(`beta.${pad(BetaCount - 1)}`)).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'каталог домальовано — маячка більше немає',
    async () => {
      const observer = installObserver();
      mockFetch();
      show();
      await firstChunk();

      observer.appear();
      await waitFor(() =>
        expect(counter()).toBe(`${String(RowsPerChunk * 2)} / ${String(TotalKeys)}`),
      );
      observer.appear();
      await waitFor(() => expect(counter()).toBe(`${String(TotalKeys)} / ${String(TotalKeys)}`));

      expect(screen.queryByTestId('ui-strings-sentinel')).toBeNull();
      expect(observer.watching()).toBe(false);
    },
    SlowEnvTimeout,
  );

  it(
    'фільтр після прокрутки скидає порцію — лічильник не бреше «200 з 150»',
    async () => {
      const observer = installObserver();
      mockFetch();
      show();
      await firstChunk();

      observer.appear();
      await waitFor(() =>
        expect(counter()).toBe(`${String(RowsPerChunk * 2)} / ${String(TotalKeys)}`),
      );

      // ⚠ The filter leaves 150 matches - MORE than a portion, but LESS than what
      // was scrolled in. It is on this interval that the difference is visible: without resetting
      // `shown` the counter would show "150 / 150" and there would be no sentinel, i.e.
      // the page would silently draw the entire filtered catalog.
      fireEvent.change(filterInput(), { target: { value: 'alpha' } });

      // ⛔ Mutation proof: remove `useEffect(() => setShown(RowsPerChunk),
      // [filter, lang])` - this line goes red ("150 / 150").
      await waitFor(() =>
        expect(counter()).toBe(`${String(RowsPerChunk)} / ${String(AlphaCount)}`),
      );
      expect(screen.getByTestId('ui-strings-sentinel')).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'збігів менше за порцію — каталог показано цілком і без маячка',
    async () => {
      installObserver();
      mockFetch();
      show();
      await firstChunk();

      fireEvent.change(filterInput(), { target: { value: 'beta.00' } });

      await waitFor(() => expect(counter()).toBe('10 / 10'));
      expect(screen.queryByTestId('ui-strings-sentinel')).toBeNull();
    },
    SlowEnvTimeout,
  );
});
