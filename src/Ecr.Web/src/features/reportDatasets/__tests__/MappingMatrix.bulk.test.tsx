import { useCallback, useMemo, useRef, useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { moveColumn, moveColumns, removeColumns, specFromTable, updateColumn, type ColumnShift, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { MappingMatrix } from '../MappingMatrix';

/**
 * integ-rds-bulk-columns: bulk column selection, deletion in one action, moving, «Undo», keyboard — and that
 * an action on one column does not redraw the other rows (so «Test» with 532 columns of the T3_00 source did not freeze on every click).
 * The texts are real, from the seed; the `t` call counter counts row renders (each row calls `kindOf` once).
 */
const calls = vi.hoisted(() => ({ kindOf: 0, header: 0 }));
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => {
    if (key === 'reportDatasets.matrix.kindOf') {
      calls.kindOf += 1;
    }

    if (key === 'reportDatasets.matrix.column') {
      calls.header += 1;
    }

    return (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    );
  },
}));

afterEach(cleanup);

function schemaOf(count: number): DatasetSourceSchema {
  return {
    viewName: 'tbl_W',
    exists: true,
    columns: Array.from({ length: count }, (_, i) => ({
      name: `C${String(i + 1).padStart(3, '0')}`,
      kind: 'Number' as const,
      typeName: 'decimal',
      isService: false,
      isCompanion: false,
    })),
  };
}

function specOf(count: number): DatasetSpec {
  return specFromTable('W', { en: 'W' }, null, { templateCode: 'T', sheetCode: 'S', tableCode: 'W', shape: 'Wide' }, schemaOf(count));
}

const spy = {
  removeColumns: vi.fn<(codes: readonly string[]) => void>(),
};

/** What the editor page does: one draft change per bulk action and «Undo» until the next edit. */
function Harness({ count, readOnly = false }: { readonly count: number; readonly readOnly?: boolean }): JSX.Element {
  const [spec, setSpec] = useState(() => specOf(count));
  const [removal, setRemoval] = useState<{ before: DatasetSpec; after: DatasetSpec; count: number } | null>(null);
  const latest = useRef(spec);
  latest.current = spec;
  const removeMany = useCallback((codes: readonly string[]) => {
    spy.removeColumns(codes);
    const before = latest.current;
    const after = removeColumns(before, codes);
    setRemoval({ before, after, count: before.columns.length - after.columns.length });
    setSpec(after);
  }, []);
  const noop = useCallback(() => undefined, []);
  const notice = useMemo(
    () =>
      removal !== null && removal.after === spec
        ? { count: removal.count, onUndo: () => setSpec(removal.before) }
        : null,
    [removal, spec],
  );
  const move = useCallback((codes: readonly string[], shift: ColumnShift) => setSpec((current) => moveColumns(current, codes, shift)), []);

  return (
    <>
      <MappingMatrix
        spec={spec}
        selected={null}
        readOnly={readOnly}
        onSelect={noop}
        onAddColumn={noop}
        onUpdateColumn={(code, patch) => setSpec((current) => updateColumn(current, code, patch))}
        onRemoveColumn={(code) => removeMany([code])}
        onMoveColumn={(code, toIndex) => setSpec((current) => moveColumn(current, code, toIndex))}
        onRemoveColumns={removeMany}
        onMoveColumns={move}
        removedNotice={notice}
      />
      <output data-testid="codes">{spec.columns.map((column) => column.code).join(',')}</output>
    </>
  );
}

const codesNow = (): string[] => (screen.getByTestId('codes').textContent ?? '').split(',').filter((code) => code.length > 0);
const box = (code: string): HTMLInputElement => screen.getByRole('checkbox', { name: `Select column ${code}` });

/** The bulk actions panel loads as a separate chunk: we wait until it appears. */
async function show(ui: JSX.Element, bar = true): Promise<void> {
  render(<TestProviders>{ui}</TestProviders>);
  if (bar) {
    await screen.findByRole('group', { name: 'Actions on selected columns' });
  }
}

describe('масовий вибір колонок', () => {
  it('кожен прапорець має доступне імʼя з кодом колонки, а лічильник каже скільки вибрано', async () => {
    const user = userEvent.setup();
    await show(<Harness count={6} />);

    expect(screen.getByRole('checkbox', { name: 'Select all columns' })).toBeTruthy();
    expect(screen.getAllByRole('checkbox')).toHaveLength(7);

    await user.click(box('C002'));
    await user.click(box('C004'));

    expect(box('C002').checked).toBe(true);
    expect(box('C003').checked).toBe(false);
    expect(document.querySelector('[data-matrix-checked-count]')?.textContent).toBe('Columns selected: 2 of 6');
  });

  it('пробіл на прапорці вибирає колонку (клавіатура)', async () => {
    const user = userEvent.setup();
    await show(<Harness count={4} />);

    box('C003').focus();
    await user.keyboard(' ');

    expect(box('C003').checked).toBe(true);
    await user.keyboard(' ');
    expect(box('C003').checked).toBe(false);
  });

  it('Shift + клік вибирає діапазон між двома клікнутими', async () => {
    const user = userEvent.setup();
    await show(<Harness count={10} />);

    await user.click(box('C002'));
    await user.keyboard('{Shift>}');
    await user.click(box('C006'));
    await user.keyboard('{/Shift}');

    expect(['C001', 'C002', 'C003', 'C004', 'C005', 'C006', 'C007'].map((code) => box(code).checked)).toEqual([false, true, true, true, true, true, false]);
  });

  it('прапорець у шапці й кнопки «вибрати всі» / «зняти вибір» працюють, Ctrl+A на прапорці вибирає всі', async () => {
    const user = userEvent.setup();
    await show(<Harness count={5} />);

    await user.click(screen.getByRole('checkbox', { name: 'Select all columns' }));
    expect(screen.getAllByRole('checkbox').every((item) => (item as HTMLInputElement).checked)).toBe(true);

    await user.click(screen.getByRole('button', { name: 'Clear selection' }));
    expect(screen.getAllByRole('checkbox').some((item) => (item as HTMLInputElement).checked)).toBe(false);
    expect(screen.getByRole('button', { name: /^Remove selected/ }).hasAttribute('disabled')).toBe(true);

    box('C002').focus();
    await user.keyboard('{Control>}a{/Control}');
    expect(box('C005').checked).toBe(true);
    expect(document.querySelector('[data-matrix-checked-count]')?.textContent).toBe('Columns selected: 5 of 5');

    await user.click(screen.getByRole('button', { name: 'Clear selection' }));
    await user.click(screen.getByRole('button', { name: 'Select all' }));
    expect(box('C001').checked).toBe(true);
  });

  it('«Видалити вибрані» — одне підтвердження й одна дія над описом, а не по запиту на колонку', async () => {
    spy.removeColumns.mockClear();
    const user = userEvent.setup();
    await show(<Harness count={8} />);

    await user.click(box('C002'));
    await user.click(box('C003'));
    await user.click(box('C007'));
    await user.click(screen.getByRole('button', { name: 'Remove selected (3)' }));

    expect(spy.removeColumns).not.toHaveBeenCalled();
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('Remove 3 columns?')).toBeTruthy();
    await user.click(within(dialog).getByTestId('confirm-verb'));

    expect(spy.removeColumns).toHaveBeenCalledTimes(1);
    expect(spy.removeColumns).toHaveBeenCalledWith(['C002', 'C003', 'C007']);
    expect(codesNow()).toEqual(['C001', 'C004', 'C005', 'C006', 'C008']);
    expect(document.querySelector('[data-matrix-checked-count]')?.textContent).toBe('Tick columns to remove or move them together. Shift + click ticks a range.');
  });

  it('«Скасувати» повертає видалені колонки на місця, а скасування у діалозі нічого не видаляє', async () => {
    const user = userEvent.setup();
    await show(<Harness count={6} />);

    await user.click(box('C002'));
    await user.click(screen.getByRole('button', { name: 'Remove selected (1)' }));
    await user.click(within(await screen.findByRole('dialog')).getByTestId('confirm-cancel'));
    expect(codesNow()).toHaveLength(6);

    await user.click(screen.getByRole('button', { name: 'Remove selected (1)' }));
    await user.click(within(await screen.findByRole('dialog')).getByTestId('confirm-verb'));
    expect(codesNow()).toHaveLength(5);
    expect(document.querySelector('[data-matrix-removed]')?.textContent).toContain('Columns removed: 1.');

    await user.click(screen.getByRole('button', { name: 'Undo' }));
    expect(codesNow()).toEqual(['C001', 'C002', 'C003', 'C004', 'C005', 'C006']);
    expect(document.querySelector('[data-matrix-removed]')).toBeNull();
  });

  it('кнопка × окремої колонки теж дає «Скасувати», а інша правка прибирає пропозицію скасування', async () => {
    const user = userEvent.setup();
    await show(<Harness count={4} />);

    await user.click(screen.getByRole('button', { name: 'Remove column C003' }));
    expect(codesNow()).toEqual(['C001', 'C002', 'C004']);
    expect(screen.getByRole('button', { name: 'Undo' })).toBeTruthy();

    await user.click(screen.getByRole('button', { name: 'Move C004 up' }));
    expect(screen.queryByRole('button', { name: 'Undo' })).toBeNull();
  });

  it('переміщення вибраних: вгору, вниз, на початок, в кінець — вибір лишається', async () => {
    const user = userEvent.setup();
    await show(<Harness count={6} />);

    await user.click(box('C004'));
    await user.click(box('C005'));
    await user.click(screen.getByRole('button', { name: 'Move up' }));
    expect(codesNow()).toEqual(['C001', 'C002', 'C004', 'C005', 'C003', 'C006']);

    await user.click(screen.getByRole('button', { name: 'To top' }));
    expect(codesNow()).toEqual(['C004', 'C005', 'C001', 'C002', 'C003', 'C006']);

    await user.click(screen.getByRole('button', { name: 'To bottom' }));
    expect(codesNow()).toEqual(['C001', 'C002', 'C003', 'C006', 'C004', 'C005']);

    await user.click(screen.getByRole('button', { name: 'Move down' }));
    expect(codesNow()).toEqual(['C001', 'C002', 'C003', 'C006', 'C004', 'C005']);
    expect(box('C004').checked && box('C005').checked).toBe(true);
  });

  it('вибір колонки, прибраної іншим шляхом, зникає з лічильника', async () => {
    const user = userEvent.setup();
    await show(<Harness count={5} />);

    await user.click(box('C002'));
    await user.click(box('C003'));
    await user.click(screen.getByRole('button', { name: 'Remove column C002' }));

    expect(document.querySelector('[data-matrix-checked-count]')?.textContent).toBe('Columns selected: 1 of 4');
  });

  it('у режимі перегляду прапорців і панелі масових дій немає', async () => {
    await show(<Harness count={3} readOnly />, false);

    expect(screen.queryAllByRole('checkbox')).toHaveLength(0);
    expect(document.querySelector('[data-matrix-bulk]')).toBeNull();
  });
});

describe('швидкодія на 532 колонках', () => {
  it('the row that adds a column: an empty cell under the ticks, as many cells as the heading, a line above', async () => {
    await show(<Harness count={3} />);
    const row = document.querySelector<HTMLTableRowElement>('tfoot tr') as HTMLTableRowElement;
    expect(row.cells[0]?.childElementCount).toBe(0);
    expect(row.cells[1]?.querySelector('input')).not.toBeNull();
    expect([...row.cells].reduce((sum, cell) => sum + cell.colSpan, 0)).toBe(document.querySelectorAll('thead th').length);
    expect(row.style.borderTop).toContain('1px solid');
  });

  it('видалення, переміщення й вибір однієї колонки не малюють решту рядків', async () => {
    await show(<Harness count={532} />);
    expect(codesNow()).toHaveLength(532);
    // The rows come in parts; what is measured is a click on a complete matrix.
    await waitFor(() => expect(document.querySelector('[data-matrix-rest]')).toBeNull(), { timeout: 30_000 });

    const click = (element: HTMLElement): number => {
      calls.kindOf = 0;
      calls.header = 0;
      fireEvent.click(element);
      // the table shell (header) is not rebuilt: otherwise the Table context changes and all cells are redrawn
      expect(calls.header).toBe(0);
      return calls.kindOf;
    };
    const buttons = (text: string): HTMLElement[] =>
      Array.from(document.querySelectorAll<HTMLElement>('button')).filter((button) => button.textContent === text);

    // a row renders itself once (one `kindOf` call per render)
    expect(click(box('C300'))).toBe(0);
    expect(click(buttons('×')[299] as HTMLElement)).toBe(0);
    expect(codesNow()).toHaveLength(531);
    expect(click(buttons('↓')[10] as HTMLElement)).toBeLessThanOrEqual(2);
    expect(click(screen.getByRole('checkbox', { name: 'Select all columns' }))).toBe(0);
  }, 60_000);

  it('вибрати всі 532 колонки й видалити їх однією дією: порожній набір, одна дія', async () => {
    spy.removeColumns.mockClear();
    const user = userEvent.setup({ delay: null });
    await show(<Harness count={532} />);

    await user.click(screen.getByRole('checkbox', { name: 'Select all columns' }));
    expect(document.querySelector('[data-matrix-checked-count]')?.textContent).toBe('Columns selected: 532 of 532');
    await user.click(screen.getByRole('button', { name: 'Remove selected (532)' }));
    await user.click(within(await screen.findByRole('dialog')).getByTestId('confirm-verb'));

    expect(spy.removeColumns).toHaveBeenCalledTimes(1);
    expect(codesNow()).toHaveLength(0);
  }, 60_000);
});
