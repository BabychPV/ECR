import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { createMemoryRouter, Link, Outlet, RouterProvider } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { UnsavedGuard } from '@/shared/ui/UnsavedGuard';
import { cancelAutosave, registerSliceSaver } from '@/features/grid/autosave';
import {
  discardPendingRows,
  openDocument,
  pendingCount,
  putPendingEdit,
  resetPending,
} from '@/features/grid/pendingStore';
import type { PendingEdit } from '@/features/grid/useCellPatch';

/**
 * `D14-12` step 3: leaving a document with unsaved edits.
 *
 * Three assertions, each in its own test, and each about a DIFFERENT decision branch:
 *   1. there are edits, saving SUCCEEDED → silent navigation, no dialog;
 *   2. there are edits, saving FAILED → dialog; «Stay» cancels the navigation;
 *   3. there are NO edits → `useBlocker` does not intervene at all.
 *
 * ⛔ The third assertion is not checked as "the page opened" - it would have opened
 * even with unconditional blocking, because an empty store settles instantly and
 * the blocker would let itself through. What is checked is the FACT of non-intervention:
 * saving (the registry's `flushUnsaved`) was never called. That is
 * why the registry is wrapped with a counter here rather than replaced with a stub -
 * the behavior stays real, only a witness is added.
 *
 * ⚠ The guard now sees the grid only through the registry (`unsavedSources.ts`), and
 * the `grid` source is registered by importing `@/features/grid/autosave` below. The witness
 * sits on the registry because that is what the guard calls.
 */

const settleCalls = vi.hoisted(() => ({ count: 0 }));

vi.mock('@/shared/ui/unsavedSources', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/shared/ui/unsavedSources')>();

  return {
    ...actual,
    flushUnsaved: async (timeoutMs?: number): Promise<boolean> => {
      settleCalls.count += 1;

      return await actual.flushUnsaved(timeoutMs);
    },
  };
});

const Document = 7;
const Table = 700;
const Period = 202609;

/** Settle timeout in tests: three seconds of the product is three seconds of the suite. */
const SettleMs = 50;

function edit(rowKey: string, columnCode: string, value: unknown): PendingEdit {
  return { rowKey, columnCode, value, isEmpty: false, baseVersion: 'v1' };
}

const unregister: (() => void)[] = [];

/** A saver that SUCCEEDED in saving: confirmed rows disappear from the store. */
function savingSaverSucceeds(): void {
  unregister.push(
    registerSliceSaver(Table, Period, (edits) => {
      discardPendingRows(
        Table,
        Period,
        edits.map((item) => item.rowKey),
      );
    }),
  );
}

/**
 * A saver whose saving FAILED.
 *
 * ⚠ It does nothing precisely because that is what a failure looks like in this system: the grid
 * shows a banner, while the edits REMAIN in the store (`DocumentGrid.save()`, the
 * `catch` branch - `discardPendingRows` is not called there).
 */
function savingSaverFails(): void {
  unregister.push(
    registerSliceSaver(Table, Period, () => {
      // The server refused: no row confirmed.
    }),
  );
}

function renderAtDocument(): void {
  const router = createMemoryRouter(
    [
      {
        path: '/',
        element: (
          <>
            <UnsavedGuard settleTimeoutMs={SettleMs} />
            <Outlet />
          </>
        ),
        children: [
          { path: 'documents/7', element: <Link to="/documents">до переліку</Link> },
          {
            path: 'documents',
            element: <p data-testid="documents-list">перелік документів</p>,
          },
        ],
      },
    ],
    { initialEntries: ['/documents/7'] },
  );

  render(
    <MantineProvider theme={theme}>
      <RouterProvider router={router} />
    </MantineProvider>,
  );
}

beforeEach(() => {
  settleCalls.count = 0;
});

afterEach(() => {
  cleanup();
  for (const off of unregister.splice(0)) off();
  cancelAutosave();
  resetPending();
});

describe('D14-12 · вихід із документа з незбереженими правками', () => {
  it('збереження вдалося — перехід проходить МОВЧКИ, без жодного діалогу', async () => {
    const user = userEvent.setup();

    openDocument(Document);
    putPendingEdit(Table, Period, edit('R1', 'C1', 12.4));
    savingSaverSucceeds();

    renderAtDocument();

    await user.click(screen.getByText('до переліку'));

    // ⛔ Here is the directive's requirement verbatim: «the dialog only if saving
    // failed». A question on every navigation trains people to answer without reading.
    expect(await screen.findByTestId('documents-list')).toBeDefined();
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(pendingCount()).toBe(0);

    // Witness: the blocker did intervene and did save - just silently.
    expect(settleCalls.count).toBe(1);
  });

  it('збереження впало — діалог з’являється, «Залишитись» скасовує перехід, правки на місці', async () => {
    const user = userEvent.setup();

    openDocument(Document);
    putPendingEdit(Table, Period, edit('R1', 'C1', 12.4));
    savingSaverFails();

    renderAtDocument();

    await user.click(screen.getByText('до переліку'));

    const dialog = await screen.findByRole('dialog');
    expect(dialog).toBeDefined();
    expect(screen.queryByTestId('documents-list')).toBeNull();

    await user.click(screen.getByTestId('unsaved-stay'));

    // They stayed where the data is: the document page, the edit in the store.
    expect(screen.getByText('до переліку')).toBeDefined();
    expect(screen.queryByTestId('documents-list')).toBeNull();
    expect(pendingCount()).toBe(1);
  });

  it('незбережених правок немає — блокувальник не втручається взагалі', async () => {
    const user = userEvent.setup();

    openDocument(Document);

    renderAtDocument();

    await user.click(screen.getByText('до переліку'));

    expect(await screen.findByTestId('documents-list')).toBeDefined();
    expect(screen.queryByRole('dialog')).toBeNull();

    // ⛔ This is exactly what breaks unconditional blocking (`shouldBlock: () => true`):
    // the navigation would still happen, but via a save that was not needed.
    expect(settleCalls.count).toBe(0);
  });
});
