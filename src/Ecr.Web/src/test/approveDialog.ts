import { waitFor } from '@testing-library/react';

/** The server's answer «nothing has changed since the submission» for a mocked `fetch`. */
export const NothingChangedSinceSubmission = {
  submittedAt: '2026-01-05T08:00:00Z',
  token: 'token-0',
  totals: { cells: 0, moreCells: false, resultChanges: 0, rowsWaitToAdd: 0, rowsWaitToRemove: 0 },
  items: [],
  nextCursor: null,
};

/** The approval waits for the list of changes: a person can't click before it is on the screen, neither can a test. */
export async function changesAreRead(dialog: HTMLElement): Promise<HTMLElement> {
  await waitFor(() => {
    const button = dialog.querySelector<HTMLButtonElement>('[data-testid="confirm-verb"]');
    if (dialog.querySelector('[data-approve-changes]') !== null && button?.disabled !== false) {
      throw new Error('the list of changes is still loading');
    }
  });

  return dialog;
}
