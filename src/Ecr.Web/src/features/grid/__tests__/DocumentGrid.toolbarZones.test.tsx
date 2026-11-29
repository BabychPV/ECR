import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * ✎ integ-ux-inspector-textsize-required AC-5 (людина 29.11, панель 9.07: «кнопки бігають по горизонталі»): статуси
 * («Saved», «Recalculating…», «N required cells empty») — НЕ між кнопками, а окремим рядком стану; кнопки — у двох зонах
 * постійного порядку (редагування ліворуч, дії з рядками праворуч). Без фіксу червоний: усе було в одній `Group`.
 * Положення кнопок у 4 станах × 3 ширини вимірює e2e `gridToolbarStable.spec.ts` (CI).
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

const Slice = {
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
      isRequired: true,
      isRequiredByMethodology: false,
      lookupRegistryDefId: null,
      ordinal: 0,
      unitId: null,
      unitSymbol: null,
    },
  ],
  rows: [{ cells: {}, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
} as unknown as TableSliceDto;

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid · стабільна панель таблиці (AC-5)', () => {
  it('редагування — ліва зона, дії з рядками — права, статуси — окремий рядок поза панеллю кнопок', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(Slice), { status: 200, headers: { 'Content-Type': 'application/json' } })));
    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202601} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const addRow = (await screen.findByText('⟦grid.addRow⟧')).closest('button') as HTMLElement;
    const toolbar = document.querySelector('[data-grid-toolbar]') as HTMLElement;
    const statusLine = document.querySelector('[data-grid-statusline]') as HTMLElement;
    expect(toolbar).not.toBeNull();
    expect(statusLine).not.toBeNull();
    expect(toolbar.contains(statusLine)).toBe(false);

    const edit = toolbar.querySelector('[data-grid-toolbar-zone="edit"]') as HTMLElement;
    const rows = toolbar.querySelector('[data-grid-toolbar-zone="rows"]') as HTMLElement;
    expect(edit.contains(screen.getByText('⟦grid.undo⟧'))).toBe(true);
    expect(rows.contains(addRow)).toBe(true);
    // Порядок зон: редагування, потім рядки.
    expect(toolbar.firstElementChild).toBe(edit);
    expect(edit.nextElementSibling).toBe(rows);

    // Лічильник обов'язкових (статус) — у рядку стану, а не серед кнопок.
    const counter = await screen.findByText(/grid\.needsInput/);
    expect(statusLine.contains(counter)).toBe(true);
    expect(toolbar.querySelector('[data-save-status], [data-recalc-status]')).toBeNull();
  });
});
