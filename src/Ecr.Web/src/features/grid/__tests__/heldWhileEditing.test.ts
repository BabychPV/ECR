import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { EditorCloseCheckMs, useHeldWhileEditing } from '../heldWhileEditing';

/**
 * ⛔ integ-fx-grid-freshness AC-3 (тестер A-03): «100», введене по 60 мс/символ, збережено як «10». Фонове перечитування зрізу
 * посеред вводу давало RevoGrid нове `source` — редактор перемальовувався з моделі, і набране губилось. Модель вводу тут —
 * поле редактора, яке перемальовування скидає до першого символу (так поводиться `revogr-edit` з новим `editCell`).
 */
afterEach(() => {
  vi.useRealTimers();
  document.body.innerHTML = '';
});

function gridWithEditor(): { container: HTMLElement; input: HTMLInputElement; close: () => void } {
  const container = document.createElement('div');
  const wrapper = document.createElement('div');
  wrapper.className = 'edit-input-wrapper';
  const input = document.createElement('input');
  wrapper.appendChild(input);
  container.appendChild(wrapper);
  document.body.appendChild(container);

  return { container, input, close: () => wrapper.remove() };
}

describe('useHeldWhileEditing', () => {
  it('refetch посеред вводу «100» (60 мс/символ): сітка не отримує нових рядків, доки редактор відкритий — набране ціле', () => {
    vi.useFakeTimers();
    const { container, input, close } = gridWithEditor();
    const first = [{ QTY: '' }];
    const { result, rerender } = renderHook(({ rows }) => useHeldWhileEditing(rows, () => container), { initialProps: { rows: first } });
    // Модель RevoGrid: нове `source` перемальовує редактор із першим символом.
    let shown = result.current;
    const typeChar = (char: string): void => {
      if (result.current !== shown) {
        input.value = input.value.slice(0, 1);
        shown = result.current;
      }
      input.value += char;
    };

    typeChar('1');
    act(() => vi.advanceTimersByTime(60));
    // Фонове перечитування зрізу (кінець перерахунку) — між першим і другим символом.
    const refetched = [{ QTY: '' }];
    rerender({ rows: refetched });
    typeChar('0');
    act(() => vi.advanceTimersByTime(60));
    typeChar('0');

    expect(input.value).toBe('100');
    expect(result.current).toBe(first);

    // Редактор закрито (Enter) — нові рядки доходять до сітки.
    close();
    act(() => vi.advanceTimersByTime(EditorCloseCheckMs * 2));
    expect(result.current).toBe(refetched);
  });

  it('AC-4: редактор закрито після коміту — нові рядки віддаються до спливу опитування, комірка не «повертається» до старого', async () => {
    const { container, close } = gridWithEditor();
    const first = [{ QTY: '10' }];
    const { result, rerender } = renderHook(({ rows }) => useHeldWhileEditing(rows, () => container), { initialProps: { rows: first } });
    // Коміт «100»: у сховищі правка — рядки нові, але редактор ще в DOM.
    const committed = [{ QTY: '100' }];
    rerender({ rows: committed });
    expect(result.current).toBe(first);

    await act(async () => {
      close();
      await Promise.resolve();
      await Promise.resolve();
    });
    expect(result.current).toBe(committed);
  });

  it('редактор закритий — нові рядки одразу', () => {
    const container = document.createElement('div');
    const { result, rerender } = renderHook(({ rows }) => useHeldWhileEditing(rows, () => container), { initialProps: { rows: [1] } });
    const next = [2];
    rerender({ rows: next });

    expect(result.current).toBe(next);
  });
});
