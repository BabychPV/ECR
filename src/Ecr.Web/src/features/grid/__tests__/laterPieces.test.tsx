import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { QueryClient } from '@tanstack/react-query';

/**
 * Grid chunk budget: parts that are not needed for the first drawing of a table come after it. What must hold: loaded - the work is done in the same
 * event; not loaded yet - it is done when the part comes; it cannot be loaded - nothing breaks and nothing stays old in silence.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/i18n')>()), t: (key: string) => key }));

beforeEach(() => vi.resetModules());
afterEach(() => {
  cleanup();
  vi.doUnmock('@/features/calculationIssues/refreshIssues');
  vi.doUnmock('@/features/grid/GridHScroll');
});

it('attachLater: installs when the part comes, never after the table is gone', async () => {
  const { attachLater } = await import('../attachLater');
  const remove = vi.fn();
  const install = vi.fn(() => remove);
  const detach = attachLater(Promise.resolve('piece'), install);
  await waitFor(() => expect(install).toHaveBeenCalledWith('piece'));
  detach();
  expect(remove).toHaveBeenCalledTimes(1);

  // Mutation: drop `gone` - listeners stay on a table that is closed, red.
  attachLater(Promise.resolve('late'), install)();
  await Promise.resolve();
  await Promise.resolve();
  expect(install).toHaveBeenCalledTimes(1);
});

it('refresh after a save: waits for the part once, then runs in the same event', async () => {
  const { whenRefreshIssues } = await import('@/features/calculationIssues/refreshIssuesPiece');
  const run = vi.fn();
  whenRefreshIssues(new QueryClient(), 7, run);
  expect(run).not.toHaveBeenCalled();
  await waitFor(() => expect(run).toHaveBeenCalledTimes(1));
  whenRefreshIssues(new QueryClient(), 7, run);
  expect(run).toHaveBeenCalledTimes(2);
});

it('refresh after a save, the part cannot be loaded: the document and its tables are read again', async () => {
  vi.doMock('@/features/calculationIssues/refreshIssues', () => {
    throw new Error('offline');
  });
  const { whenRefreshIssues } = await import('@/features/calculationIssues/refreshIssuesPiece');
  const client = new QueryClient();
  const keys = [['document', 7, 202609, 'calculation-issues', null], ['document-tables-status', 7, 202609]];
  for (const key of keys) client.setQueryData(key, []);
  whenRefreshIssues(client, 7, () => undefined);
  // Mutation: remove the fallback - the lists stay as they were before the save, red.
  for (const key of keys) await waitFor(() => expect(client.getQueryState(key)?.isInvalidated).toBe(true));
});

it('the scroll of the table: an empty track in its place until the bar comes', async () => {
  const { GridHScroll } = await import('../GridHScrollSlot');
  const { container } = render(<GridHScroll resolveHost={() => null} container={() => null} watch="t1" />);
  expect(container.querySelector('.ecr-hscroll-wrap .ecr-hscroll-rail')).not.toBeNull();
  expect(screen.queryByTestId('grid-hscroll')).toBeNull();
  expect(await screen.findByTestId('grid-hscroll')).not.toBeNull();
});

it('the scroll of the table cannot be loaded: the empty track stays, the page lives', async () => {
  vi.doMock('@/features/grid/GridHScroll', () => {
    throw new Error('offline');
  });
  const { GridHScroll } = await import('../GridHScrollSlot');
  const { container } = render(<GridHScroll resolveHost={() => null} container={() => null} watch="t1" />);
  await new Promise((resolve) => setTimeout(resolve, 50));
  expect(container.querySelector('.ecr-hscroll-wrap .ecr-hscroll-rail')).not.toBeNull();
});
