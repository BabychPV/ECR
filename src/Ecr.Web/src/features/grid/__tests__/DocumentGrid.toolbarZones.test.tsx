import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid, NarrowToolbarQuery } from '../DocumentGrid';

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
    {
      code: 'C2',
      dataType: 'Decimal',
      defaultValue: null,
      displayFormat: null,
      header: 'Колонка 2',
      id: 2,
      isReadOnly: false,
      isRequired: false,
      isRequiredByMethodology: false,
      lookupRegistryDefId: null,
      ordinal: 1,
      unitId: null,
      unitSymbol: null,
    },
  ],
  rows: [{ cells: {}, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
} as unknown as TableSliceDto;

afterEach(() => {
  cleanup();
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

  /*
   * ✎ AC-5 п.3–4 (рішення координатора 29.11 — без боргів): рідкісні дії й фільтри — у меню «View ▾» (закріплення колонок
   * НЕ в панелі кнопок); на вузькому вікні «Delete row» / «Lock rows» — у «⋯», «Add row» лишається на місці.
   */
  it('«View ▾»: закріплення колонок — у спливаючому меню, не в панелі; відкривається кліком', async () => {
    show();
    const view = (await screen.findByText('⟦grid.toolbar.view⟧')).closest('button') as HTMLElement;
    const toolbar = document.querySelector('[data-grid-toolbar]') as HTMLElement;
    expect(toolbar.querySelector('[data-grid-toolbar-zone="edit"]')?.contains(view)).toBe(true);

    // Закрите меню — у DOM немає прихованого `role=dialog` (вставка поза сіткою, Esc повного екрана).
    expect(document.querySelector('[data-grid-view-dropdown]')).toBeNull();
    expect(toolbar.textContent).not.toContain('grid.frozenColumns');

    fireEvent.click(view);
    const dropdown = await waitFor(() => {
      const found = document.querySelector('[data-grid-view-dropdown]');
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    expect(toolbar.contains(dropdown)).toBe(false);
    expect(await within(dropdown).findByRole('combobox', { name: /grid\.frozenColumns\.label/ })).toBeTruthy();
    expect(document.querySelector('[data-grid-more-menu]')).toBeNull();
  });

  it('вузьке вікно: «⋯» з діями рядків; «Add row» лишається в панелі', async () => {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: query === NarrowToolbarQuery,
      media: query,
      onchange: null,
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
      addListener: () => undefined,
      removeListener: () => undefined,
      dispatchEvent: () => false,
    }));
    show();
    const addRow = (await screen.findByText('⟦grid.addRow⟧')).closest('button') as HTMLElement;
    const rows = document.querySelector('[data-grid-toolbar-zone="rows"]') as HTMLElement;
    const more = rows.querySelector('[data-grid-more-menu]') as HTMLElement;
    expect(more).not.toBeNull();
    expect(more.getAttribute('aria-label')).toBe('⟦grid.toolbar.more⟧');
    expect(rows.contains(addRow)).toBe(true);
    // «Add row» — перед «⋯» (порядок не змінюється).
    expect(addRow.compareDocumentPosition(more) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(document.querySelector('[data-grid-more-dropdown]')).toBeNull();
    fireEvent.click(more);
    await waitFor(() => expect(document.querySelector('[data-grid-more-dropdown]')).not.toBeNull());
    expect(more.getAttribute('aria-expanded')).toBe('true');
  });
});

function show(): void {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(Slice), { status: 200, headers: { 'Content-Type': 'application/json' } })));
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202601} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}
