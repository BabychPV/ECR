import { describe, it, expect } from 'vitest';
import { HistoryLimit, UndoStack, type CellEdit } from '@/features/grid/undo';

/**
 * Undo/Redo of ≥50 steps is criterion FQ-1 #6. Requires an **own command
 * model**: not all grid libraries let it be embedded without a fork, and this
 * is exactly what the Stage 0 prototype verifies.
 */
function edit(value: number): CellEdit {
  return { rowKey: 'R1', columnCode: 'C1', before: value - 1, after: value };
}

describe('Undo/Redo', () => {
  it('скасовує останню зміну', () => {
    const stack = new UndoStack('t1');
    stack.push({ label: 'Правка', edits: [edit(10)] });

    const undone = stack.undo();

    expect(undone).toEqual([{ rowKey: 'R1', columnCode: 'C1', before: 10, after: 9 }]);
    expect(stack.canUndo).toBe(false);
    expect(stack.canRedo).toBe(true);
  });

  it('ФВ-14.4: тримає щонайменше 50 кроків історії', () => {
    const stack = new UndoStack('t1');

    for (let i = 0; i < HistoryLimit + 10; i++) {
      stack.push({ label: `Крок ${i}`, edits: [edit(i)] });
    }

    expect(HistoryLimit).toBeGreaterThanOrEqual(50);
    expect(stack.depth).toBe(HistoryLimit);

    // The OLDEST step is evicted: the last fifty remain available.
    for (let i = 0; i < HistoryLimit; i++) {
      expect(stack.undo()).not.toBeNull();
    }

    expect(stack.undo()).toBeNull();
  });

  it('повторює скасовану зміну', () => {
    const stack = new UndoStack('t1');
    stack.push({ label: 'Правка', edits: [edit(10)] });
    stack.undo();

    expect(stack.redo()).toEqual([{ rowKey: 'R1', columnCode: 'C1', before: 9, after: 10 }]);
    expect(stack.canUndo).toBe(true);
  });

  it('скидає історію при переході на іншу таблицю', () => {
    // ⛔ A step applied to a foreign slice would write the value into cells with
    // the same codes but of another document, and it would look like
    // an ordinary edit.
    const stack = new UndoStack('t1');
    stack.push({ label: 'Правка', edits: [edit(10)] });

    expect(stack.rescope('t2')).toBe(true);
    expect(stack.canUndo).toBe(false);
    expect(stack.canRedo).toBe(false);

    // Switching again to the same table does not touch the history.
    expect(stack.rescope('t2')).toBe(false);
  });

  it('вставка діапазону — це ОДИН крок історії, а не сотні', () => {
    const stack = new UndoStack('t1');

    const paste = Array.from({ length: 300 }, (_, i) => ({
      rowKey: `R${i}`,
      columnCode: 'C1',
      before: null,
      after: i,
    }));

    stack.push({ label: 'Вставка 300 комірок', edits: paste });

    expect(stack.depth).toBe(1);
    expect(stack.undo()).toHaveLength(300);
    expect(stack.canUndo).toBe(false);
  });

  it('нова правка після скасування стирає гілку повтору', () => {
    const stack = new UndoStack('t1');
    stack.push({ label: 'Перша', edits: [edit(1)] });
    stack.undo();
    stack.push({ label: 'Друга', edits: [edit(2)] });

    expect(stack.canRedo).toBe(false);
  });

  it('порожній крок в історію не потрапляє', () => {
    // A pressed and cancelled key must not eat up the history depth.
    const stack = new UndoStack('t1');
    stack.push({ label: 'Нічого не змінилося', edits: [] });

    expect(stack.depth).toBe(0);
  });
});
