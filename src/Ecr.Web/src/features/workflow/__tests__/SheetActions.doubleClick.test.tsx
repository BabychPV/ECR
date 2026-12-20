import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { settleAndFlushEdits } from '@/features/grid/settleEdits';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { SheetActions } from '../SheetActions';

/**
 * AN-28 P2-2: while the typed input is being saved (a frame + the PATCH round trip), Submit did not show
 * busyness, and a second click queued a second POST submit
 * (the review probe: flush, flush, POST submit, POST submit).
 */

const CurrentUser = {
  denies: [],
  grants: { 'Project:7': 'Manage' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Document.View'],
  simulatedForUserId: null,
  userId: 9,
  userName: 'tester',
};

const log: string[] = [];
/** Releases the server answer to `POST …/submit`; `null` - the request has not arrived yet. */
let respond: (() => void) | null = null;

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) return json(CurrentUser);
      // ✎ D-441: the submission target is the period from the request, the sheet is unsubmitted (as the server counts it for a draft).
      if (url.includes('/submission-target')) {
        const period = Number(new URL(url, 'http://localhost').searchParams.get('periodKey'));

        return json({
          targetPeriodKey: period,
          nextPeriodKey: null,
          periods: [{ periodKey: period, state: 'Open', sheetStatus: 'Draft', submittable: true }],
          monthColumns: [],
        });
      }
      if (url.includes('/submit')) {
        log.push('POST submit');
        /*
         * The server does not answer instantly: a double click during this time must not pass either.
         * ✎ B145: the answer is given BY THE TEST itself (`respond`), not by a 100 ms timer. Under load
         * `waitFor` noticed `POST submit` later than 100 ms, and "a click while the server is answering"
         * landed already AFTER the answer - on the closing dialog (which submitted again; the product
         * defect is closed in `lazyDialogs.tsx`, the proof is `SheetActions.closedDialogConfirm.test.tsx`).
         */
        await new Promise<void>((resolve) => {
          respond = resolve;
        });
      }

      return json({});
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, 202601], {
    businessKey: 'DOC-1',
    createdAt: '2026-01-01T00:00:00Z',
    id: 1,
    nameL10n: null,
    projectId: 7,
    sheetCount: 1,
    sheetStates: {},
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={1} sheetDefId={2} periodKey={202601} state="Draft" />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

let unregister: (() => void) | null = null;

/** A "grid" with typed input that is saved for 300 ms. */
function slowDirtyGrid(): void {
  let dirty = true;
  unregister = registerUnsavedSource('an28-p2-2', {
    hasUnsaved: () => dirty,
    flush: async () => {
      log.push('flush');
      await new Promise((resolve) => setTimeout(resolve, 300));
      dirty = false;

      return true;
    },
  });
}

afterEach(() => {
  unregister?.();
  unregister = null;
  log.length = 0;
  respond = null;
  vi.unstubAllGlobals();
});

describe('AN-28 P2-2: Submit під час збереження набраного', () => {
  it('кнопка зайнята, повторні кліки не дають другого POST submit', async () => {
    mockFetch();
    slowDirtyGrid();
    show();

    // ✎ UAT-p3 №1: the button opens a confirmation; "Submit" in the dialog submits, and exactly it is clicked twice.
    fireEvent.click(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }));
    const button = await screen.findByRole('button', { name: '⟦document.submit⟧' });
    fireEvent.click(button);
    // A synchronous second click - before any render.
    fireEvent.click(button);

    await waitFor(() => {
      expect(button.hasAttribute('data-loading') || (button as HTMLButtonElement).disabled).toBe(true);
    });
    fireEvent.click(button);

    await waitFor(() => {
      expect(log).toEqual(['flush', 'POST submit']);
    });
    // A click while the server is still answering: the answer is held by the test, so this is exactly "while", under any load.
    expect(respond).not.toBeNull();
    fireEvent.click(button);
    expect(log).toEqual(['flush', 'POST submit']);

    // The server answered, the action ended (the button is no longer busy) - the dialog closes.
    respond?.();
    await waitFor(() => {
      expect(button.hasAttribute('data-loading')).toBe(false);
    });
    // Clicks on a closing dialog while its button is still in the DOM (the closing animation).
    await waitFor(() => {
      if (button.isConnected) fireEvent.click(button);
      expect(button.isConnected).toBe(false);
    });
    // The same frame + tick that the action waits for before the request: an unguarded repeated POST would already have gone.
    await settleAndFlushEdits();
    await settleAndFlushEdits();

    expect(log).toEqual(['flush', 'POST submit']);
  });
});
