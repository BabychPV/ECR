import { Suspense, useState, type JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { GridDialogsNotLoaded } from '@/features/grid/gridDialogsNotLoaded';
import type { GridDialogsProps } from '@/features/grid/GridDialogs';
import { DialogNotLoaded, InlineNotLoaded, lazyPart } from '../lazyPart';
import { pageReload } from '../pageReload';
import { registerUnsavedSource } from '../unsavedSources';

/** What stands in the place of a dialog that was not loaded: it can always be closed, and a closed one is not on the screen. */
beforeEach(() => void vi.spyOn(console, 'error').mockImplementation(() => undefined));
afterEach(() => vi.restoreAllMocks());

const close = (): HTMLElement => screen.getByRole('button', { name: /common\.close/ });

it('a dialog: shown while it is asked for, takes the focus, is closed the way the dialog is, and gives the focus back', async () => {
  function Host(): JSX.Element {
    const [opened, setOpened] = useState(false);

    return (
      <>
        <button type="button" onClick={() => setOpened(true)}>open</button>
        <DialogNotLoaded onRetry={() => undefined} part={{ opened, onClose: () => setOpened(false) }} />
      </>
    );
  }
  render(<MantineProvider><Host /></MantineProvider>);
  expect(screen.queryByRole('alert')).toBeNull();
  const opener = screen.getByText('open');
  opener.focus();
  fireEvent.click(opener);
  expect(document.activeElement).toBe(screen.getByRole('button', { name: /common\.partTryAgain/ }));

  fireEvent.click(close());
  expect(screen.queryByRole('alert')).toBeNull();
  await waitFor(() => expect(document.activeElement).toBe(opener));
});

it.each(['onCancel', 'onOpenedChange'])('a dialog that closes itself through %s is closed through it', (name) => {
  const called = vi.fn();
  render(<MantineProvider><DialogNotLoaded onRetry={() => undefined} part={{ [name]: called }} /></MantineProvider>);
  fireEvent.click(close());
  expect(called).toHaveBeenCalledTimes(1);
});

it('the rare dialogs of the grid: silent while none is open; an edit that waits for a confirmation is given up only by «Close»', () => {
  const none = {
    data: undefined, rounded: [], showRounded: false, onCloseRounded: vi.fn(), rejected: [], rejectedClipped: { rows: 0, columns: 0 }, onCloseRejected: vi.fn(),
    confirmHint: null, onCancelConfirm: vi.fn(), onConfirmEdit: vi.fn(), batchCount: null, onCancelBatch: vi.fn(), onConfirmBatch: vi.fn(),
  } satisfies GridDialogsProps;
  const view = (part: GridDialogsProps): JSX.Element => <MantineProvider><GridDialogsNotLoaded onRetry={() => undefined} part={part} /></MantineProvider>;
  const { rerender } = render(view(none));
  expect(screen.queryByRole('alert')).toBeNull();

  rerender(view({ ...none, confirmHint: 'outside the window' }));
  expect(none.onCancelConfirm).not.toHaveBeenCalled();
  fireEvent.click(close());
  expect(none.onCancelConfirm).toHaveBeenCalledTimes(1);
  expect(none.onConfirmEdit).not.toHaveBeenCalled();
});

it('Esc closes the message of a dialog, and what is under it stays open', () => {
  const close = vi.fn();
  const under = vi.fn();
  render(<MantineProvider><div onKeyDown={under}><DialogNotLoaded onRetry={() => undefined} part={{ onClose: close }} /></div></MantineProvider>);
  const focused = document.activeElement as HTMLElement;
  expect(focused.getAttribute('data-mantine-stop-propagation'), 'a dialog of Mantine under it listens on the window').toBe('true');
  fireEvent.keyDown(focused, { key: 'Escape' });
  expect(close).toHaveBeenCalledTimes(1);
  expect(under).not.toHaveBeenCalled();
});

it('a button in a line, after a new version: the first message is short, after «Try again» the advice and «Reload the page» are on the screen', async () => {
  let kept = false; // What the reload saves first.
  const reloaded = vi.spyOn(pageReload, 'run').mockImplementation(() => undefined);
  const flush = vi.fn(async () => kept);
  const forget = registerUnsavedSource('test', { hasUnsaved: () => !kept, unsavedCount: () => 3, flush });
  const Part = lazyPart(() => Promise.reject(new TypeError('Failed to fetch dynamically imported module')), InlineNotLoaded);
  render(<MantineProvider><Suspense fallback="loading"><Part /></Suspense></MantineProvider>);
  const short = await screen.findByRole('button', { name: /common\.partNotLoadedShort/ });
  expect(screen.queryByText(/common\.partNotLoaded⟧/)).toBeNull();

  fireEvent.click(short);
  expect(await screen.findByText(/common\.partNotLoaded⟧/)).toBeDefined();
  const reload = screen.getByRole('button', { name: /common\.reloadPage/ });

  // Not saved: it is said, and the page is not reloaded over it.
  fireEvent.click(reload);
  expect(await screen.findByText(/unsaved\.staleFailed/)).toBeDefined();
  expect(flush).toHaveBeenCalledTimes(1);
  expect(reloaded).not.toHaveBeenCalled();

  kept = true;
  fireEvent.click(reload);
  expect(reloaded).toHaveBeenCalledTimes(1);
  forget();
  fireEvent.keyDown(screen.getByRole('button', { name: /common\.partTryAgain/ }), { key: 'Escape' });
  expect(screen.queryByText(/common\.partNotLoaded⟧/)).toBeNull();
  expect(document.activeElement).toBe(screen.getByRole('button', { name: /common\.partNotLoadedShort/ }));
});
