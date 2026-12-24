import type { ReactNode } from 'react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications, notificationsStore } from '@mantine/notifications';
import { QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, fireEvent, renderHook, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { compactSlice } from '../../sliceFetch';
import { usePagedSlice } from '../usePagedSlice';
import { At, client, pageDto } from './paging.fixtures';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

const Total = 1000;
const PageRows = 100;
let broken = false;

beforeEach(() => {
  broken = false;
  apiFetch.mockImplementation((url: string) => {
    if (url.includes('/compact?rows=')) {
      const rows = Array.from({ length: PageRows }, (_, i) => ({ rowKey: `r${String(i)}`, rowVersion: 'v', rowKind: 'Data', cells: { amount: String(i) } }));
      const slice = { ...At, columns: [{ id: 1, code: 'amount' }], rows, cellPermissions: {}, cellConfirmations: {} };
      return Promise.resolve({ ...compactSlice(slice as never), totalRows: Total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
    }
    const page = /rows\?from=(\d+)&count=(\d+)/.exec(url);
    if (broken || page === null) return Promise.reject(new Error('down'));
    return Promise.resolve(pageDto(Number(page[1]), Number(page[2]), Total));
  });
});
afterEach(() => {
  cleanup();
  notifications.clean();
  apiFetch.mockReset();
});

function mount() {
  const c = client();
  const wrapper = ({ children }: { children: ReactNode }) => (
    <MantineProvider>
      <Notifications />
      <QueryClientProvider client={c}>{children}</QueryClientProvider>
    </MantineProvider>
  );
  return renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey), { wrapper });
}

/** Opened, then the server fails for the rows somebody scrolls to. */
async function scrolledToFailure() {
  const hook = mount();
  await waitFor(() => expect(hook.result.current.data).toBeDefined());
  broken = true;
  act(() => hook.result.current.onViewport(950, 999));
  await waitFor(() => expect(document.querySelector('[data-page-failed]')).not.toBeNull(), { timeout: 5_000 });
  return hook;
}

describe('rows on the screen that could not be read', () => {
  it('said once, with a retry that reads them', async () => {
    const { result } = await scrolledToFailure();
    expect(document.body.textContent).toContain('grid.rowsNotLoaded');
    expect(document.querySelectorAll('[data-page-failed]')).toHaveLength(1);

    broken = false;
    fireEvent.click(screen.getByRole('button', { name: /grid\.query\.retry/ }));
    await waitFor(() => expect(result.current.data?.rows[975]?.rowKey).toBe('r975'));
    await waitFor(() => expect(document.querySelector('[data-page-failed]')).toBeNull());
  });

  it('a retry that fails says it again', async () => {
    await scrolledToFailure();
    const before = apiFetch.mock.calls.length;
    fireEvent.click(screen.getByRole('button', { name: /grid\.query\.retry/ }));
    await waitFor(() => expect(apiFetch.mock.calls.length).toBeGreaterThan(before));
    await waitFor(() => expect(document.querySelector('[data-page-failed]')).not.toBeNull());
  });

  it('goes away by itself when the rows come, and with the grid', async () => {
    const { result, unmount } = await scrolledToFailure();
    broken = false;
    act(() => result.current.onViewport(940, 999));
    await waitFor(() => expect(document.querySelector('[data-page-failed]')).toBeNull());

    broken = true;
    act(() => result.current.onViewport(450, 499));
    await waitFor(() => expect(document.querySelector('[data-page-failed]')).not.toBeNull());
    unmount();
    await waitFor(() => expect(notificationsStore.getState().notifications).toEqual([]));
  });
});
