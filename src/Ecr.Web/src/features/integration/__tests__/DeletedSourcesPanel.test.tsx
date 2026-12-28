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
        <DeletedSourcesPanel readOnly={false} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('DeletedSourcesPanel', () => {
  it('порожній кошик (і лише відновлені) — секція є з рядком «кошик порожній», без таблиці (тестер b85, MED)', async () => {
    respond([row({ state: 'Restored', canRestore: false })]);
    show();

    await waitFor(() => expect(document.querySelector('[data-deleted-sources-empty]')).not.toBeNull());
    expect(calls.some((c) => c.path === '/api/v1/source-deletions')).toBe(true);
    expect(document.querySelector('[data-deleted-sources]')).not.toBeNull();
    expect(document.querySelector('[data-deleted-source]')).toBeNull();
  });

  it('AC-4: порожній список — видно ТЕКСТ рядка «Trash is empty…» (ключ sources.trash.empty), без таблиці', async () => {
    respond([]);
    show();

    const empty = await waitFor(() => {
      const node = document.querySelector('[data-deleted-sources-empty]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });
    expect(empty.textContent).toContain('sources.trash.empty');
    expect(document.querySelector('[data-deleted-source]')).toBeNull();
  });

  it('AC-4: лише Restored — той самий видимий текст порожнього кошика', async () => {
    respond([row({ state: 'Restored', canRestore: false })]);
    show();

    const empty = await waitFor(() => {
      const node = document.querySelector('[data-deleted-sources-empty]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });
    expect(empty.textContent).toContain('sources.trash.empty');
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
    expect(document.querySelector('[data-deleted-source="CS_9"]')?.textContent).toContain('sources.page.purgedRows');

    fireEvent.click(restore);
    await waitFor(() => expect(calls).toContainEqual({ method: 'POST', path: '/api/v1/data-sources/7/restore' }));
  });

  it('стирання зупинене блоком — причина з переліком у рядку кошика (L-рев’ю #1300 HIGH-1)', async () => {
    respond([
      row({
        state: 'PurgeBlocked',
        blocked: { key: 'err.ECR-JOB-0409.sourceDeleteApproved', items: [{ code: 'DOC-1', detail: '2026-02' }] },
        blockedAt: '2027-01-16T09:00:00Z',
      }),
    ]);
    show();

    const reason = await waitFor(() => {
      const node = document.querySelector('[data-source-trash-blocked="err.ECR-JOB-0409.sourceDeleteApproved"]');
      expect(node).not.toBeNull();
      return node as HTMLElement;
    });
    expect(reason.textContent).toContain('DOC-1 (2026-02)');
    expect(document.querySelector('[data-restore-source="PI-OLD"]')).not.toBeNull();
  });
});
