import { describe, expect, it } from 'vitest';
import { EcrApiError, type EcrProblem } from '@/api/client';
import type { PendingEdit } from '../useCellPatch';
import { cellsOfSaveError, rejectedCellReasons } from '../saveErrors';

/**
 * Finding 2 (High, Stage 1): the real reason a save was refused
 * ("Column "C1" expects a number.", ECR-CELL-0422) reached the client correctly,
 * but was shown nowhere - neither in a banner nor on the cell itself. `cellsOfSaveError`
 * is the part of the fix that determines WHICH cell to highlight with the
 * `.ecr-cell-save-error` marker (modelled on `.ecr-cell-required-input-blocked`, Q-306).
 *
 * ⛔ Two server response forms - both REAL, neither invented:
 *  1. Batch validation (`PatchCellsHandler.EnsureValidationPasses`) puts
 *     a ready `extensions2.cells: [{rowKey, columnCode, ruleCode, message}]`.
 *  2. A value read refusal (`CellValueReader.Mismatch`, the one behind
 *     "Column "C1" expects a number.") carries only `extensions2.columnCode` -
 *     the row is taken from the cells the client ITSELF just tried to write.
 */

function problem(overrides: Partial<EcrProblem> = {}): EcrProblem {
  return {
    title: 'Відмова',
    status: 422,
    errorCode: 'ECR-CELL-0422',
    correlationId: 'c1',
    ...overrides,
  };
}

function edit(rowKey: string, columnCode: string): PendingEdit {
  return { rowKey, columnCode, value: 'abc', isEmpty: false, baseVersion: 'v1' };
}

describe('cellsOfSaveError', () => {
  it('форма 1: сервер уже назвав перелік комірок ({cells: [...]}) — повертається як є', () => {
    const error = new EcrApiError(
      problem({
        detail: 'Валідація відхилила запис: комірок із помилкою — 1.',
        extensions2: {
          cells: [{ rowKey: 'R1', columnCode: 'C1', ruleCode: 'ECR-CELL-0422', message: 'Колонка «C1» очікує число.' }],
        },
      }),
    );

    expect(cellsOfSaveError(error, [])).toEqual([
      { rowKey: 'R1', columnCode: 'C1', ruleCode: 'ECR-CELL-0422', message: 'Колонка «C1» очікує число.' },
    ]);
  });

  it('форма 2: лише columnCode — рядок береться з комірок, які клієнт САМ намагався записати', () => {
    const error = new EcrApiError(
      problem({
        detail: 'Колонка «C1» очікує число.',
        extensions2: {
          columnCode: 'C1',
          expected: 'число',
          actualKind: 'String',
          messageKey: 'err.ECR-CELL-0422.expectsNumber',
        },
      }),
    );

    const attempted = [edit('R1', 'C1'), edit('R2', 'C2')];

    // ⛔ Exactly the Stage 1 repro: only a cell with THIS column among those actually
    // sent in THIS patch is marked - not the whole table and not a column
    // that was not in this patch at all.
    expect(cellsOfSaveError(error, attempted)).toEqual([
      { rowKey: 'R1', columnCode: 'C1', ruleCode: 'ECR-CELL-0422', message: 'Колонка «C1» очікує число.' },
    ]);
  });

  it('ФВ-14.9a: подробиця БЕЗ messageKey на комірку не йде — замість неї назва відмови', () => {
    // ⛔ The mutation "return `message: error.message`" gives here the raw Ukrainian
    // developer sentence - a language the product does not have (`D-95`).
    const error = new EcrApiError(
      problem({ title: 'Validation failed', detail: 'Колонка «C1» очікує число.', extensions2: { columnCode: 'C1' } }),
    );

    expect(cellsOfSaveError(error, [edit('R1', 'C1')]).map((c) => c.message)).toEqual(['Validation failed']);
  });

  it('форма 2 з кількома рядками тієї самої колонки в одному патчі — позначаються всі', () => {
    const error = new EcrApiError(
      problem({ detail: 'Колонка «C1» очікує число.', extensions2: { columnCode: 'C1' } }),
    );

    const attempted = [edit('R1', 'C1'), edit('R2', 'C1'), edit('R3', 'C2')];

    expect(cellsOfSaveError(error, attempted).map((c) => c.rowKey)).toEqual(['R1', 'R2']);
  });

  it('жодної відомої форми (ні cells, ні columnCode) — порожній список, а не здогад', () => {
    const error = new EcrApiError(
      problem({ errorCode: 'ECR-CELL-0409', detail: 'Конфлікт', extensions2: { conflicts: [] } }),
    );

    expect(cellsOfSaveError(error, [edit('R1', 'C1')])).toEqual([]);
  });

  it('без extensions2 узагалі — порожній список', () => {
    const error = new EcrApiError(problem({ detail: 'Щось пішло не так' }));

    expect(cellsOfSaveError(error, [edit('R1', 'C1')])).toEqual([]);
  });
});

describe('rejectedCellReasons (D2: причина відмови DV у банері)', () => {
  it('віддає текст правила з cells[].message, без дублів і без безіменних колонок', () => {
    const error = new EcrApiError(
      problem({
        extensions2: {
          messageKey: 'err.ECR-CELL-0422.validationBlocked',
          cellCount: '2',
          cells: [
            { rowKey: 'R1', columnCode: 'C1', ruleCode: 'DV_X', message: 'Value must be <= 672' },
            { rowKey: 'R1', columnCode: 'C1', ruleCode: 'DV_X', message: 'Value must be <= 672' },
            { rowKey: 'R2', columnCode: 'C1', ruleCode: 'DV_X', message: 'Value must be <= 672' },
            { rowKey: 'R3', columnCode: 'C2', ruleCode: 'DV_Y', message: '   ' },
            { rowKey: 'R4', ruleCode: 'DV_Z', message: 'без колонки' },
          ],
        },
      }),
    );

    expect(rejectedCellReasons(error)).toEqual([
      { rowKey: 'R1', columnCode: 'C1', message: 'Value must be <= 672' },
      { rowKey: 'R2', columnCode: 'C1', message: 'Value must be <= 672' },
    ]);
  });

  it('не EcrApiError або без cells — порожній список', () => {
    expect(rejectedCellReasons(new Error('boom'))).toEqual([]);
    expect(rejectedCellReasons(new EcrApiError(problem()))).toEqual([]);
  });
});