import { expect } from 'vitest';
import { waitFor } from '@testing-library/react';

/**
 * Shared locators of the `/admin/jobs` tests (UI-28).
 *
 * ⚠ A list row is recognized by the state icon (`data-status-state`), not by
 * text: the state label comes from the catalog, not from the server code.
 */
export function rowOfState(state: string): HTMLElement {
  const row = document.querySelector(`[data-status-state="${state}"]`)?.closest('tr') ?? null;
  expect(row, `рядок задачі у стані «${state}»`).not.toBeNull();

  return row as HTMLElement;
}

/** Waits until a row in this state appears in the list. */
export async function findRowOfState(state: string): Promise<HTMLElement> {
  await waitFor(() => expect(document.querySelector(`tr [data-status-state="${state}"]`)).not.toBeNull());

  return rowOfState(state);
}

/**
 * Job drawer from a row in this state.
 *
 * ✎ UI-28: actions («Cancel job», «Restart», result file) moved from the row to
 * the drawer footer (mockup `/admin/jobs`): the button in the row is only the job name, and
 * it opens the drawer (`?panel=<jobId>`).
 */
export async function openDrawerOf(state: string): Promise<HTMLElement> {
  const row = await findRowOfState(state);
  const open = row.querySelector('[data-job-open]') as HTMLElement;
  open.click();

  return waitFor(() => {
    const node = document.querySelector(`[data-panel="${open.getAttribute('data-job-open') ?? ''}"]`);
    expect(node).not.toBeNull();

    return node as HTMLElement;
  });
}
