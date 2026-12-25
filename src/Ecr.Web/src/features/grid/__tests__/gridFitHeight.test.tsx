import { render } from '@testing-library/react';
import { useCallback, useRef, type JSX } from 'react';
import { describe, expect, it } from 'vitest';
import { GridHeight, GridHeightVar, gridHeightFor, useGridFitHeight } from '../gridFitHeight';
import { TableSlotMinHeight } from '../SheetTables';

/** ✎ doc-head-a2: the grid fits in the window under the header — "Go to" does not move the page, and the target is visible (issuesGoToNoPageScroll + R40). */
describe('gridFitHeight', () => {
  it('висота — з місця під верхом слота мінус обвʼязка слота, не вище 70vh і не нижче 12rem чи 30 % вікна', () => {
    expect(gridHeightFor(300)).toBe('max(max(12rem, 30dvh), min(70vh, calc(100dvh - 468px)))');
    expect(gridHeightFor(-5)).toBe('max(max(12rem, 30dvh), min(70vh, calc(100dvh - 168px)))');
  });

  it('поправка на виміряну прокрутку сторінки зменшує сітку, але в межах стелі (fx-b82-ui-meds)', () => {
    expect(gridHeightFor(300, 45)).toBe('max(max(12rem, 30dvh), min(70vh, calc(100dvh - 513px)))');
    expect(gridHeightFor(300, -9)).toBe('max(max(12rem, 30dvh), min(70vh, calc(100dvh - 459px)))');
    expect(gridHeightFor(300, -9999)).toBe('max(max(12rem, 30dvh), min(70vh, calc(100dvh - 388px)))');
    expect(gridHeightFor(300, 9999)).toBe('max(max(12rem, 30dvh), min(70vh, calc(100dvh - 708px)))');
  });

  it('сітка, перший екран і зарезервована висота слота читають одну змінну', () => {
    expect(GridHeight).toBe('var(--ecr-grid-h, 70vh)');
    expect(TableSlotMinHeight).toBe('calc(var(--ecr-grid-h, 70vh) + 160px)');
  });

  function Probe({ enabled }: { readonly enabled: boolean }): JSX.Element {
    const slot = useRef<HTMLDivElement | null>(null);
    const first = useCallback(() => slot.current, []);
    useGridFitHeight(first, enabled);

    return (
      <div data-testid="host">
        <div ref={slot} />
      </div>
    );
  }

  it('ставить змінну на батька слотів і прибирає її при розмонтуванні; вимкнено (на весь екран) — не ставить', () => {
    const { getByTestId, unmount } = render(<Probe enabled />);
    const host = getByTestId('host');
    expect(host.style.getPropertyValue(GridHeightVar)).toBe(gridHeightFor(0));
    unmount();
    expect(host.style.getPropertyValue(GridHeightVar)).toBe('');

    const off = render(<Probe enabled={false} />);
    expect(off.getByTestId('host').style.getPropertyValue(GridHeightVar)).toBe('');
  });
});
