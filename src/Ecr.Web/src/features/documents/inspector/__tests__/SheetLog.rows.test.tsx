import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { SheetLog } from '../SheetLog';

/**
 * Журнал аркуша: додавання й видалення рядка (`kind: RowChange`) — окремий рядок з дією, автором, таблицею · ключем
 * рядка і походженням; без значень комірок і без переходу в комірку (адреси колонки немає).
 */
const RowItem = {
  kind: 'RowChange',
  at: '2026-10-29T10:00:00Z',
  byDisplayName: 'land-owner',
  origin: 'Import',
  periodKey: 202610,
  rowKey: 'NEW_7',
  rowLabelL10n: null,
  columnDefId: null,
  columnCode: null,
  columnHeaderL10n: null,
  columnDataType: null,
  tableCode: 'T1',
  tableNameL10n: null,
  oldValue: null,
  newValue: null,
  action: 'RowAdded',
  fromState: null,
  toState: null,
  reason: null,
};

function mount(items: unknown[], more: object = {}): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify({ items, nextCursor: null, ...more }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    })),
  );

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <SheetLog
          documentId={1}
          periodKey={202610}
          sheet={{ sheetDefId: 2, code: 'S', name: 'Sheet' }}
          onOpenCell={() => undefined}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetLog: додавання й видалення рядків', () => {
  it('F183L1: says that some entries may be missing, also when it lists none', async () => {
    mount([], { mayMissEntries: true });

    expect(await screen.findByText(/inspector\.sheetHistoryMayMiss/)).toBeTruthy();
  });

  it('додано і видалено рядок — окремі події з таблицею, ключем, автором і походженням, без кнопки переходу', async () => {
    mount([{ ...RowItem, action: 'RowDeleted', origin: 'UserEdit', rowKey: 'OLD_3' }, RowItem]);

    const deleted = await screen.findByText('OLD_3', { exact: false });
    const deletedRow = deleted.closest('[data-inspector-sheet-event]');
    expect(deletedRow?.getAttribute('data-inspector-sheet-event')).toBe('RowDeleted');

    const added = screen.getByText('NEW_7', { exact: false }).closest('[data-inspector-sheet-event]');
    expect(added?.getAttribute('data-inspector-sheet-event')).toBe('RowAdded');
    expect(added?.textContent).toContain('land-owner');
    expect(added?.textContent).toContain('Import');
    expect(added?.querySelector('[data-inspector-row-where]')?.textContent).toBe('T1 · NEW_7');

    // Значень комірок і переходу в комірку немає: рядок журналу рядків не є кнопкою.
    expect(added?.querySelector('[data-inspector-old], [data-inspector-new]')).toBeNull();
    expect(added?.querySelector('button')).toBeNull();
  });

  it('рядок з номером у журналі - «Row N», а не технічний ключ (ux-tester-b48-meds AC-2)', async () => {
    mount([{ ...RowItem, rowKey: 'a3f9c2d1e0b74c58', rowOrdinal: 4 }]);

    const where = await screen.findByText(/^T1 · .*4$/);
    expect(where.textContent).not.toContain('a3f9c2d1e0b74c58');
  });
  it('додано рядок, номера немає (старий запис журналу) - не hex-ключ, а «Row (added by a user)» (fx-b48-meds AC-2)', async () => {
    mount([{ ...RowItem, rowKey: '7ddd46c4a3f9c2d1e0b74c58aa11bb22', rowOrdinal: null }]);

    const where = await screen.findByText(/^T1 · ⟦grid\.rowLabelHeader⟧ ⟦row\.addedByUser⟧$/);
    expect(where.textContent).not.toContain('7ddd46c4');
  });

  it('додано рядок із номером на екрані від сервера - «Row 1» (fx-b48-meds AC-2)', async () => {
    mount([{ ...RowItem, rowKey: '7ddd46c4a3f9c2d1e0b74c58aa11bb22', rowOrdinal: 1 }]);

    expect((await screen.findByText(/^T1 · /)).textContent).toBe('T1 · ⟦grid.rowLabelHeader⟧ 1');
  });

  it('rows changed by a template version migration: a translated origin and action, the system as the author', async () => {
    const migrated = { ...RowItem, byDisplayName: 'system', origin: 'VersionMigration' };
    mount([{ ...migrated, action: 'RowDeleted', rowKey: 'GONE_1' }, { ...migrated, action: 'RowRestored', rowKey: 'BACK_2' }]);

    const deleted = (await screen.findByText('GONE_1', { exact: false })).closest('[data-inspector-sheet-event]');
    expect(deleted?.textContent).toContain('⟦audit.origin⟧: ⟦audit.originLabel.VersionMigration⟧');
    expect(deleted?.querySelector('[data-inspector-author]')?.textContent).toBe('⟦audit.systemAuthor⟧');

    const restored = screen.getByText('BACK_2', { exact: false }).closest('[data-inspector-sheet-event]');
    expect(restored?.textContent).toContain('⟦inspector.rowRestored⟧');
    expect(restored?.textContent).not.toContain('RowRestored');
  });

  it('an entry without a row: the results of the sheet are out of date, and what to do - no table and no row', async () => {
    mount([{ ...RowItem, byDisplayName: 'system', origin: 'VersionMigration', action: 'ResultsOutOfDate', rowKey: '' }]);

    const entry = (await screen.findByText('⟦documents.calculationResultsStale⟧')).closest('[data-inspector-sheet-event]');
    expect(entry?.querySelector('[data-inspector-row-where]')?.textContent).toBe('⟦inspector.resultsOutOfDateHint⟧');
    expect(entry?.textContent).toContain('⟦audit.originLabel.VersionMigration⟧');
  });

  it.each([
    ['FormulasNotWorkedOut', 'inspector.resultsOutOfDateFormulasHint'],
    ['SheetReturned', 'inspector.resultsOutOfDateReturnedHint'],
    ['MethodologyPublished', 'inspector.resultsOutOfDateMethodologyHint'],
    ['CalculationSettings', 'inspector.resultsOutOfDateSettingsHint'],
    ['HeaderChanged', 'inspector.resultsOutOfDateHeaderHint'],
    ['SheetNameChanged', 'inspector.resultsOutOfDateSheetNameHint'],
    ['ReadByOtherMonth', 'inspector.resultsOutOfDateOtherMonthHint'],
    ['RegistryChanged', 'inspector.resultsOutOfDateRegistryHint'],
  ])('out of date because of %s: the entry without a row has its own reason', async (origin, hint) => {
    mount([{ ...RowItem, byDisplayName: 'system', origin, action: 'ResultsOutOfDate', rowKey: '' }]);

    const entry = (await screen.findByText('⟦documents.calculationResultsStale⟧')).closest('[data-inspector-sheet-event]');
    expect(entry?.querySelector('[data-inspector-row-where]')?.textContent).toBe(`⟦${hint}⟧`);
    expect(entry?.textContent).toContain(`⟦audit.originLabel.${origin}⟧`);
  });
});
