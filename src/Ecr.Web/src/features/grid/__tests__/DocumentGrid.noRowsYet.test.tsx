import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * ✎ integ-sheet-open-table AC-4 (human 29.11, doc 96 Dust 6.01: "empty grid"): a table without any rows says
 * "No rows yet · Add row" instead of staying silent with an empty field. Without the fix it is red: the caption is missing.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

function slice(rows: TableSliceDto['rows']): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202601,
    tableInstanceId: 1,
    columns: [
      {
        code: 'C1',
        dataType: 'Decimal',
        defaultValue: null,
        displayFormat: null,
        header: 'Колонка 1',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        lookupRegistryDefId: null,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows,
  } as unknown as TableSliceDto;
}

function show(rows: TableSliceDto['rows'], readOnly = false): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (init?.method === 'POST' && url.includes('/rows')) {
      return new Response(JSON.stringify({ rowKey: 'new', rowVersion: 'v1' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }
    return new Response(JSON.stringify(slice(rows)), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  vi.stubGlobal('fetch', fetchMock);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202601} readOnly={readOnly} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return fetchMock;
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid · порожня динамічна таблиця (AC-4)', () => {
  it('0 рядків — «No rows yet · Add row»; кнопка додає рядок', async () => {
    const fetchMock = show([]);

    const line = await waitFor(() => {
      const found = document.querySelector('[data-grid-no-rows]');
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    expect(line.textContent).toContain('⟦grid.noRowsYet⟧');
    const add = line.querySelector<HTMLButtonElement>('[data-grid-no-rows-add]');
    expect(add?.textContent).toContain('⟦grid.addRow⟧');

    fireEvent.click(add as HTMLButtonElement);
    await waitFor(() => {
      expect(fetchMock.mock.calls.some(([, init]) => (init as RequestInit | undefined)?.method === 'POST')).toBe(true);
    });
  });

  it('є рядок — напису немає', async () => {
    show([{ cells: { C1: 1 }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Dynamic', rowVersion: 'v1' }] as unknown as TableSliceDto['rows']);

    await screen.findAllByText('⟦grid.addRow⟧');
    expect(document.querySelector('[data-grid-no-rows]')).toBeNull();
  });
});
