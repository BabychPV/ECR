import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { AuditPage } from '@/pages/admin/AuditPage';
import { ConsistencyIssuesPage } from '@/pages/admin/ConsistencyIssuesPage';
import { FilterBar } from '@/shared/ui/FilterBar';
import { testTheme } from '@/test/render';

/**
 * A URL-bound field loses no typed keystroke, even when
 * the URL lags.
 *
 * ⛔ Live stand (2026-09-24, `drop-repro.mjs`, CPU throttled 4×, 5
 * of 5): "Row key" on `/admin/audit?documentId=1` typing `R12345` left
 * `"R"`/`"5"`, "Rule" on `/admin/consistency` typing `CNS-0123` — `"C3"`, `"S3"`.
 * The field was CONTROLLED by the URL value, and react-router applies navigation
 * as a transition, i.e. later than the input event: React returned the old value to the field
 * between keystrokes, and the next key landed on top of the old one.
 *
 * Here the slow render is simulated directly: `setSearchParams` and `navigate` are applied with
 * a `LagMs` delay, so each key arrives while the URL still carries the old
 * value, and late echoes of intermediate values arrive IN THE MIDDLE of typing.
 *
 * ⛔ Mutation proofs (verified):
 *  1. restore in the field `value={rowKey ?? ''}` / `value={rule}` / in
 *     `FilterBar.SearchField` `value={value ?? ''}` (the field is again controlled
 *     by the URL) — the corresponding case goes red: the field has the last key or
 *     a late intermediate value;
 *  2. in `useFieldDraft.ts` replace `if (!focused) setValue(external)` with
 *     `setValue(external)` — all three typing cases go red.
 */

const LagMs = 40;

vi.mock('react-router-dom', async (importOriginal) => {
  const actual = await importOriginal<typeof import('react-router-dom')>();
  const { useCallback } = await import('react');

  return {
    ...actual,
    useSearchParams: (...args: Parameters<typeof actual.useSearchParams>) => {
      const [params, setParams] = actual.useSearchParams(...args);
      const lagged = useCallback<typeof setParams>(
        (...call) => {
          setTimeout(() => setParams(...call), LagMs);
        },
        [setParams],
      );

      return [params, lagged] as const;
    },
    // ⚠ `useUrlState` setters navigate via `useNavigate` (they build the query from the live
    // URL, not from a `setSearchParams` snapshot), so the lag is simulated here too.
    useNavigate: () => {
      const navigate = actual.useNavigate();

      return useCallback<typeof navigate>(
        ((...call: Parameters<typeof navigate>) => {
          setTimeout(() => void navigate(...(call as [never])), LagMs);
        }) as typeof navigate,
        [navigate],
      );
    },
  };
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function serveEmpty(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://x');
      if (url.pathname === '/api/v1/me') return json({ permissions: [], denies: [], grants: {} });

      return json({ items: [], nextCursor: null, totalCount: 0 });
    }),
  );
}

let search = '';

function LocationProbe(): null {
  search = useLocation().search;

  return null;
}

function show(page: JSX.Element, path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[path]}>
        <QueryClientProvider client={client}>
          {page}
          <LocationProbe />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

/** Typing with a pause shorter than the URL lag: echoes arrive in the middle of typing. */
async function typeWhileUrlLags(input: HTMLElement, text: string): Promise<void> {
  const user = userEvent.setup({ delay: LagMs / 2 });
  await user.type(input, text);
}

const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, LagMs * 4));

/**
 * The URL has caught up with the field: its `key` is `expected`.
 *
 * ⛔ Not a single `expect` after `settle()`: on a loaded runner (job `shuffle`, seed 23107, 11 workers) the last
 * echo arrived later than 160 ms, and the URL still held the intermediate `R1234`. Echoes come in turn with the same
 * lag, so when the URL carries the last value the rest have already arrived — the field is checked again after that.
 */
async function urlCaughtUp(key: string, expected: string | null): Promise<void> {
  await waitFor(() => expect(new URLSearchParams(search).get(key)).toBe(expected));
}

describe("поле, прив'язане до адреси, при запізнілій адресі", () => {
  it(
    '/admin/audit «Row key»: R12345 — у полі рівно R12345, адреса наздоганяє; «Reset» очищає поле',
    async () => {
      serveEmpty();
      show(<AuditPage />, '/admin/audit?documentId=1');

      const input = await screen.findByRole<HTMLInputElement>(
        'textbox',
        { name: '⟦audit.rowKey⟧' },
        { timeout: SlowEnvTimeout },
      );

      await typeWhileUrlLags(input, 'R12345');
      expect(input.value).toBe('R12345');

      await settle();
      expect(input.value).toBe('R12345');
      await urlCaughtUp('rowKey', 'R12345');
      expect(input.value).toBe('R12345');

      // An external change (a button moves focus) — the field accepts it.
      await userEvent.setup().click(screen.getByRole('button', { name: '⟦audit.reset⟧' }));
      await waitFor(() => expect(input.value).toBe(''));
      await urlCaughtUp('rowKey', null);
    },
    SlowEnvTimeout,
  );

  it(
    '/admin/consistency «Rule»: обране правило лишається в полі, адреса наздоганяє',
    async () => {
      serveEmpty();
      show(<ConsistencyIssuesPage />, '/admin/consistency');

      // ✎ 24.11: "Rule" — a list of known rules (select): per-character typing, whose keys a late
      // URL could swallow, no longer EXISTS — the choice is single and atomic. What remains to guard: the choice is not lost or replaced
      // by a late echo — after the URL lag the field holds exactly the chosen rule, and the URL holds its code.
      // ⚠ Difference from typing fields: `FilterBar.SelectField` is controlled by the URL, so during the lag (here 40 ms)
      // the field shows the previous value; this causes no data loss (the same component in all list filters).
      const user = userEvent.setup({ delay: LagMs / 2 });
      const input = await screen.findByLabelText<HTMLInputElement>('⟦consistency.rule⟧', undefined, {
        timeout: SlowEnvTimeout,
      });

      await user.click(input);
      await user.click(await screen.findByRole('option', { name: '⟦consistency.rule.BROKEN_FK⟧' }));

      await settle();
      expect(input.value).toBe('⟦consistency.rule.BROKEN_FK⟧');
      await urlCaughtUp('ruleCode', 'BROKEN_FK');
      expect(input.value).toBe('⟦consistency.rule.BROKEN_FK⟧');
    },
    SlowEnvTimeout,
  );

  it(
    'FilterBar (пошук): documents — у полі рівно набране; «Clear filters» очищає поле',
    async () => {
      show(<FilterBar search={{ label: 'Search' }} />, '/');

      const input = screen.getByRole<HTMLInputElement>('textbox', { name: 'Search' });

      await typeWhileUrlLags(input, 'documents');
      expect(input.value).toBe('documents');

      await settle();
      expect(input.value).toBe('documents');
      await urlCaughtUp('q', 'documents');
      expect(input.value).toBe('documents');

      await userEvent.setup().click(screen.getByRole('button', { name: '×' }));
      await waitFor(() => expect(input.value).toBe(''));
      await urlCaughtUp('q', null);
    },
    SlowEnvTimeout,
  );
});
