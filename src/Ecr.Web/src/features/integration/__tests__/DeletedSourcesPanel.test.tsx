import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DeletedSourcesPanel } from '../DeletedSourcesPanel';

/** integ-source-delete-cascade: кошик джерел — рядки, «Restore» лише там, де сервер дозволяє. */
function row(overrides: Record<string, unknown>): Record<string, unknown> {
  return {
    id: 1,
    kind: 'DataSource',
    objectId: 7,
    code: 'PI-OLD',
    name: 'PI-OLD',
    dataSourceId: 7,
    reason: 'retired',
    deletedAt: '2026-12-17T08:00:00Z',
    deletedByUserId: 1,
    purgeAfter: '2027-01-16T08:00:00Z',
    state: 'Deleted',
    canRestore: true,
    jobId: 'job-1',
    rowsPurged: 0,
    rowsTotal: 0,
    ...overrides,
  };
}

const calls: { method: string; path: string }[] = [];

function respond(rows: Record<string, unknown>[]): void {
  calls.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      calls.push({ method: init?.method ?? 'GET', path });
      const body = path.endsWith('/restore') ? { ...rows[0], state: 'Restored', canRestore: false } : rows;
      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DeletedSourcesPanel />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DeletedSourcesPanel', () => {
  it('порожній кошик (і лише відновлені) — секції немає', async () => {
    respond([row({ state: 'Restored', canRestore: false })]);
    show();

    await waitFor(() => expect(calls.some((c) => c.path === '/api/v1/source-deletions')).toBe(true));
    expect(document.querySelector('[data-deleted-sources]')).toBeNull();
  });

  it('Restore — POST на адресу виду об’єкта; без canRestore кнопки немає', async () => {
    respond([
      row({}),
      row({ id: 2, kind: 'CalcSubject', objectId: 31, code: 'CS_9', state: 'Purging', canRestore: false, rowsPurged: 5, rowsTotal: 9 }),
    ]);
    show();

    const restore = await waitFor(() => {
      const node = document.querySelector<HTMLButtonElement>('[data-restore-source="PI-OLD"]');
      expect(node).not.toBeNull();
      return node as HTMLButtonElement;
    });
    expect(document.querySelector('[data-restore-source="CS_9"]')).toBeNull();
    expect(document.querySelector('[data-deleted-source="CS_9"]')?.textContent).toContain('sources.trash.purging');

    fireEvent.click(restore);
    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', path: '/api/v1/data-sources/7/restore' }));
  });
});
