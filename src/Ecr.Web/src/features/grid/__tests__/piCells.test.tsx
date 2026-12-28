import { beforeAll, describe, expect, it, vi } from 'vitest';
import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ColumnDto, PatchCellsRequest, TableSliceDto } from '@/api/types';
import { gridColumns } from '@/features/grid/DocumentGrid';
import { NoLocalFlags, cellStateOf } from '@/features/grid/cellState';
import { overrideIntentOf } from '@/features/grid/formulaOverride';
import { restorableCellsIn } from '@/features/grid/restorableCells';
import { buildRequest } from '@/features/grid/cellPatchRequest';
import { markOverrideReason, resetOverrideReasons } from '@/features/grid/overrideReasons';
import { applyPatchToSlice } from '@/features/grid/sliceApply';
import FormulaOverrideReasonDialog from '@/features/grid/FormulaOverrideReasonDialog';
import {
  loadPiText,
  loadedPiText,
  overrideKindOf,
  piSourceOf,
  restoreLabelOf,
  type PiSourceCell,
} from '@/features/grid/piCells';
import { isPiCell, piManualHint, piSourceHint } from '@/features/grid/piCellText';

/**
 * ✎ D-603 (step 7): PI cells on the grid. Scenario: formula column F1 (allows manual), monthly column M1 bound
 * to PI in rows r1..r3; r2 is a manual value instead of PI, r3 is manual with a binding that no longer allows manual; r4 is M1 without
 * a binding. The mechanics are the same as D-461 (`formulaOverride.test.ts`); here: the marker, the wording and restoring the PI value.
 */
function column(code: string, dataType: string): ColumnDto {
  return { code, dataType, header: code, isReadOnly: false } as unknown as ColumnDto;
}

function source(overrides: Partial<PiSourceCell> = {}): PiSourceCell {
  return {
    aggregation: 'TimeWeightedAvg',
    allowManualOverride: true,
    bindingId: 7,
    foldedAt: '2026-12-01T02:00:00Z',
    isStep: false,
    percentGood: null,
    piValue: '12.5',
    window: { kind: 'CalendarMonth', startDay: 1, startHour: 0, startMonthOffset: 0, endDay: 1, endHour: 0, endMonthOffset: 1 },
    windowStart: '2026-11-01T00:00:00Z',
    windowEnd: '2026-12-01T00:00:00Z',
    ...overrides,
  };
}

function slice(withSources = true): TableSliceDto {
  return {
    tableInstanceId: 11,
    periodKey: 202611,
    columns: [column('F1', 'Formula'), column('M1', 'Decimal')],
    rows: ['r1', 'r2', 'r3', 'r4'].map((rowKey, ordinal) => ({
      rowKey,
      ordinal,
      rowKind: 'Data',
      rowVersion: 'v1',
      isOrphaned: false,
      label: null,
      cells: { F1: '2', M1: rowKey === 'r2' ? '500' : '12.5' },
    })),
    cellPermissions: {},
    cellConfirmations: {},
    formulaOverride: {
      canOverride: true,
      overridableColumns: ['F1'],
      overridableCells: withSources ? ['r1:M1', 'r2:M1'] : [],
      manualCells: withSources
        ? {
            'r2:M1': { reason: 'meter broken', setBy: 'Admin', setAt: '2026-12-02T10:00:00Z', source: 'Pi', piValue: '12.5', piFoldedAt: '2026-12-01T02:00:00Z' },
            'r3:M1': { reason: 'old', setBy: null, setAt: '2026-12-01T10:00:00Z', source: 'Pi', piValue: null, piFoldedAt: null },
            'r1:F1': { reason: 'formula', setBy: 'Admin', setAt: '2026-12-02T10:00:00Z', source: 'Formula' },
          }
        : {},
    },
    sourceCells: withSources
      ? { 'r1:M1': source(), 'r2:M1': source(), 'r3:M1': source({ allowManualOverride: false, piValue: null, foldedAt: null }) }
      : null,
  } as unknown as TableSliceDto;
}

/** What `cellProperties` of the real column gives the cell. */
function propsOf(data: TableSliceDto, rowKey: string, code: string): Record<string, string | undefined> {
  const columns = gridColumns(data, false, NoLocalFlags, {}, { blocked: new Map(), warning: new Map() });
  const found = columns.find((candidate) => candidate.prop === code);
  const props = found?.cellProperties?.({
    model: { __rowKey: rowKey },
    prop: code,
    rowIndex: 0,
    colIndex: 0,
    column: found,
    data: [],
    type: 'rgRow',
    colType: 'rgCol',
  } as never) as Record<string, string | undefined> | undefined;

  return props ?? {};
}

// ⚠ PI texts are a lazy module; the grid loads it when the slice has PI cells (`usePiText`).
beforeAll(async () => {
  await loadPiText();
});

describe('лінивий модуль текстів', () => {
  it('після завантаження — у кеші модуля (сітка читає його синхронно)', () => {
    expect(loadedPiText()?.piSourceHint).toBe(piSourceHint);
  });
});

describe('факти PI-комірки', () => {
  it('прив’язка — з словника зрізу; таблиця без прив’язок — null', () => {
    expect(piSourceOf(slice(), 'r1', 'M1')?.bindingId).toBe(7);
    expect(piSourceOf(slice(), 'r4', 'M1')).toBeNull();
    expect(piSourceOf(slice(false), 'r1', 'M1')).toBeNull();
    expect(isPiCell(slice(), 'r2', 'M1')).toBe(true);
    expect(isPiCell(slice(), 'r1', 'F1')).toBe(false);
  });

  it('усі гетери читають словник, а не перебирають рядки (O(1) на комірку)', () => {
    const data = slice();
    const rows = vi.spyOn(data.rows, 'find');
    for (let i = 0; i < 100; i++) piSourceOf(data, 'r1', 'M1');
    expect(rows).not.toHaveBeenCalled();
  });
});

describe('підказки', () => {
  it('значення PI: значення, згортка, проміжок, час оновлення; покриття — якщо відоме', () => {
    const hint = piSourceHint(source());
    expect(hint).toContain('grid.pi.hint');
    expect(hint).toContain('value=12.5');
    expect(hint).toContain('grid.pi.agg.TimeWeightedAvg');
    expect(hint).toMatch(/from=.+, to=.+, when=.+/);
    expect(hint).not.toContain('grid.pi.coverage');
    expect(piSourceHint(source({ percentGood: '97.5' }))).toContain('grid.pi.coverage');
  });

  it('значення PI ще немає — так і сказано', () => {
    expect(piSourceHint(source({ piValue: null, foldedAt: null }))).toContain('grid.pi.hintNoValue');
  });

  it('ручне замість PI: причина, хто, коли', () => {
    const manual = slice().formulaOverride?.manualCells['r2:M1'];
    if (manual === undefined) throw new Error('немає ручної комірки');
    const hint = piManualHint(manual);
    expect(hint).toContain('grid.pi.manualHint');
    expect(hint).toContain('reason=meter broken');
    expect(hint).toContain('author=Admin');
  });
});

describe('позначка на сітці', () => {
  it('PI-комірка: клас ecr-cell-pi, атрибут, підказка PI і «можна замінити» словами PI', () => {
    const props = propsOf(slice(), 'r1', 'M1');
    expect(props.class).toContain('ecr-cell-pi');
    expect(props.title).toContain('grid.pi.hint');
    expect(props.title).toContain('grid.pi.overridableHint');
    expect(props.title).not.toContain('grid.formulaOverride.overridableHint');
  });

  it('ручне замість PI: позначка ручного + PI, підказка «замість PI», не «формули»', () => {
    const props = propsOf(slice(), 'r2', 'M1');
    expect(props.class).toContain('ecr-cell-formula-manual');
    expect(props.class).toContain('ecr-cell-pi');
    expect(props['data-formula-manual']).toBe('true');
    expect(props.title).toContain('grid.pi.manualHint');
    expect(props.title).not.toContain('grid.formulaOverride.hint');
  });

  it('формула й комірка без прив’язки — без позначки PI; ручне замість формули — старі слова', () => {
    expect(propsOf(slice(), 'r4', 'M1').class ?? '').not.toContain('ecr-cell-pi');
    const formula = propsOf(slice(), 'r1', 'F1');
    expect(formula.class).toContain('ecr-cell-formula-manual');
    expect(formula.class).not.toContain('ecr-cell-pi');
    expect(formula.title).toContain('grid.formulaOverride.hint');
    expect(propsOf(slice(false), 'r1', 'M1').class ?? '').not.toContain('ecr-cell-pi');
  });

  it('PI-комірку без ручного значення досі показано обчисленою (знак замінює CSS)', () => {
    const m1 = slice().columns[1] as ColumnDto;
    expect(cellStateOf(slice(), 'r1', m1)).toBe('calculated');
    expect(cellStateOf(slice(), 'r2', m1)).toBeNull();
  });
});

describe('правка і повернення', () => {
  it('нове значення в PI-комірці — через причину (діалог словами PI); видалення в ручній — повернення', () => {
    const s = slice();
    expect(overrideIntentOf(s, 'r1', 'M1', '5')).toBe('reason');
    expect(overrideIntentOf(s, 'r1', 'M1', null)).toBe('noop');
    expect(overrideIntentOf(s, 'r2', 'M1', null)).toBe('restore');
    expect(overrideIntentOf(s, 'r3', 'M1', '5')).toBe('restoreOnly');
    expect(overrideKindOf(s, [{ rowKey: 'r1', columnCode: 'M1' }])).toBe('Pi');
    expect(overrideKindOf(s, [{ rowKey: 'r1', columnCode: 'M1' }, { rowKey: 'r2', columnCode: 'F1' }])).toBe('Mixed');
    expect(overrideKindOf(s, [{ rowKey: 'r2', columnCode: 'F1' }])).toBe('Formula');
    expect(overrideKindOf(slice(false), [{ rowKey: 'r1', columnCode: 'M1' }])).toBe('Formula');
  });

  it('кнопка повернення: «Повернути значення з PI» для ручних замість PI, змішано — «обчислені значення»', () => {
    const s = slice();
    const cells = restorableCellsIn(s, { fromRow: 1, toRow: 2, fromColumn: 1, toColumn: 1 }, 0);
    expect(cells).toEqual([
      { rowKey: 'r2', columnCode: 'M1' },
      { rowKey: 'r3', columnCode: 'M1' },
    ]);
    expect(restoreLabelOf(overrideKindOf(s, cells), cells.length)).toContain('grid.pi.restoreMany');
    expect(restoreLabelOf('Pi', 1)).toContain('grid.pi.restore');
    expect(restoreLabelOf('Mixed', 2)).toContain('grid.pi.restoreMixed');
    expect(restoreLabelOf('Formula', 1)).toContain('grid.formulaOverride.restore');
  });

  it('point 61: a typed number whose formula is gone is cleared or corrected, and nothing is "restored"', () => {
    resetOverrideReasons();
    const base = slice(false);
    const mark = { reason: 'measured', setBy: 'Admin', setAt: '2026-12-02T10:00:00Z', source: 'None' };
    const s = { ...base, formulaOverride: { ...base.formulaOverride, overridableColumns: [], overridableCells: ['r2:M1'], manualCells: { 'r2:M1': mark } } } as TableSliceDto;
    const cell = { rowKey: 'r2', columnCode: 'M1' };
    expect(overrideIntentOf(s, 'r2', 'M1', '5')).toBe('reason');
    expect(overrideIntentOf(s, 'r2', 'M1', null)).toBe('restore');
    expect(overrideKindOf(s, [cell])).toBe('None');
    expect(overrideKindOf(s, [cell, { rowKey: 'r1', columnCode: 'F1' }])).toBe('Formula');
    expect(restoreLabelOf('None', 1)).toContain('grid.typed.clear');
    expect(restoreLabelOf('None', 2)).toContain('grid.typed.clearMany');

    markOverrideReason(11, 202611, [cell], 'read again');
    const typed = applyPatchToSlice(
      s, buildRequest(11, 202611, [{ ...cell, value: '7', isEmpty: false, baseVersion: 'v1' }]), { appliedCells: 1, rowVersions: {} } as never, 'Admin');
    expect(overrideKindOf(typed, [cell])).toBe('None');

    const cleared = applyPatchToSlice(
      typed, buildRequest(11, 202611, [{ ...cell, value: null, isEmpty: false, baseVersion: 'v1' }]), { appliedCells: 1, rowVersions: {} } as never);
    expect(cleared.formulaOverride?.manualCells).toEqual({});
    expect(overrideIntentOf(cleared, 'r2', 'M1', '5')).toBe('none');
  });

  it('повернення = PATCH null без причини; після відповіді — позначку знято, у комірці значення PI', () => {
    resetOverrideReasons();
    const request = buildRequest(11, 202611, [
      { rowKey: 'r2', columnCode: 'M1', value: null, isEmpty: false, baseVersion: 'v1' },
    ]);
    const cell = request.rows[0]?.cells[0];
    expect(cell?.value ?? null).toBeNull();
    expect(cell).not.toHaveProperty('overrideReason');

    const next = applyPatchToSlice(slice(), request, { appliedCells: 1, rowVersions: {} } as never, 'Admin');
    expect(next.formulaOverride?.manualCells['r2:M1']).toBeUndefined();
    expect(next.rows.find((row) => row.rowKey === 'r2')?.cells.M1).toBe('12.5');
  });

  it('повернення, коли значення PI ще немає, — комірка порожня (як на сервері)', () => {
    const request = {
      tableInstanceId: 11,
      periodKey: 202611,
      origin: 'UserEdit',
      rows: [{ rowKey: 'r3', baseVersion: 'v1', cells: [{ columnCode: 'M1', value: null, isEmpty: false }] }],
    } as unknown as PatchCellsRequest;
    const next = applyPatchToSlice(slice(), request, { appliedCells: 1, rowVersions: {} } as never);
    expect(next.rows.find((row) => row.rowKey === 'r3')?.cells).not.toHaveProperty('M1');
  });

  it('нове ручне замість PI — з причиною в запиті; після відповіді — ручна позначка, комірка лишається PI-коміркою', () => {
    resetOverrideReasons();
    markOverrideReason(11, 202611, [{ rowKey: 'r1', columnCode: 'M1' }], 'why');
    const request = buildRequest(11, 202611, [
      { rowKey: 'r1', columnCode: 'M1', value: '9', isEmpty: false, baseVersion: 'v1' },
    ]);
    expect(request.rows[0]?.cells[0]?.overrideReason).toBe('why');

    const next = applyPatchToSlice(slice(), request, { appliedCells: 1, rowVersions: {} } as never, 'Admin', new Date('2026-12-03T00:00:00Z'));
    expect(next.formulaOverride?.manualCells['r1:M1']).toEqual({
      reason: 'why',
      setBy: 'Admin',
      setAt: '2026-12-03T00:00:00.000Z',
    });
    expect(isPiCell(next, 'r1', 'M1')).toBe(true);
    expect(next.rows.find((row) => row.rowKey === 'r1')?.cells.M1).toBe('9');
    resetOverrideReasons();
  });

  it('діалог причини для PI — заголовок і текст словами PI', () => {
    render(
      <MantineProvider>
        <FormulaOverrideReasonDialog count={1} initialReason="" kind="Pi" onSave={vi.fn()} onCancel={vi.fn()} />
      </MantineProvider>,
    );
    expect(document.body.textContent).toContain('grid.pi.dialogTitle');
    expect(document.body.textContent).toContain('grid.pi.dialogBody');
    expect(document.body.textContent).not.toContain('grid.formulaOverride.dialogTitle');
  });
});
