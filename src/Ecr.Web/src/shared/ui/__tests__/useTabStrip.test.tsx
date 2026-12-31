import { useRef, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { useTabStrip } from '../useTabStrip';

/** F397 T1: ten tabs of 100 px; the open one stays in sight when the strip changes its width, unless the person has scrolled the strip. */
const Tab = 100;
const Count = 10;
let width = 600;
let extra = 0;
let left = 0;
let observers: (() => void)[] = [];

function Strip({ active }: { readonly active: number }): JSX.Element {
  const list = useRef<HTMLDivElement>(null);
  useTabStrip(list, String(active), Count);
  return (
    <div role="tablist" ref={list}>
      {Array.from({ length: Count }, (_, n) => (
        <button key={n} type="button" role="tab" aria-selected={n === active} data-n={n}>
          {n}
        </button>
      ))}
    </div>
  );
}

const isStrip = (element: Element): boolean => element.getAttribute('role') === 'tablist';
/** The open tab is `extra` wider than the others. */
const whole = (): number => Tab * Count + extra;

function boxOf(this: HTMLElement): DOMRect {
  if (isStrip(this)) return new DOMRect(0, 0, width, 30);
  const wide = this.getAttribute('aria-selected') === 'true';
  return new DOMRect(Number(this.dataset['n']) * Tab - left, 0, Tab + (wide ? extra : 0), 30);
}

/** The browser tells of the new sizes: first of the scroll it had to correct, then of the size. */
function layout(change: { readonly width?: number; readonly extra?: number }): void {
  width = change.width ?? width;
  extra = change.extra ?? extra;
  const kept = Math.min(left, Math.max(0, whole() - width));
  act(() => {
    if (kept !== left) {
      left = kept;
      fireEvent.scroll(screen.getByRole('tablist'));
    }
    observers.forEach((tell) => tell());
  });
}

function personScrolls(to: number): void {
  left = to;
  fireEvent.scroll(screen.getByRole('tablist'));
}

function expectInSight(n: number): void {
  expect(n * Tab).toBeGreaterThanOrEqual(left);
  expect((n + 1) * Tab + extra).toBeLessThanOrEqual(left + width);
}

beforeEach(() => {
  width = 600;
  extra = 0;
  left = 0;
  observers = [];
  vi.stubGlobal(
    'ResizeObserver',
    class {
      private readonly tell: () => void;
      public constructor(tell: () => void) {
        this.tell = tell;
      }
      public observe(): void {
        if (!observers.includes(this.tell)) observers.push(this.tell);
      }
      public unobserve(): void {}
      public disconnect(): void {
        observers = observers.filter((tell) => tell !== this.tell);
      }
    },
  );
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(boxOf);
  vi.spyOn(Element.prototype, 'clientWidth', 'get').mockImplementation(() => width);
  vi.spyOn(Element.prototype, 'scrollWidth', 'get').mockImplementation(() => Math.max(whole(), width));
  vi.spyOn(Element.prototype, 'scrollLeft', 'get').mockImplementation(() => left);
  vi.spyOn(Element.prototype, 'scrollLeft', 'set').mockImplementation((to: number) => {
    left = Math.min(Math.max(0, to), Math.max(0, whole() - width));
  });
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('useTabStrip: the open tab stays in sight', () => {
  it.each([4, 5, 9])('tab %i: the strip becomes narrower', (active) => {
    render(<Strip active={active} />);
    expectInSight(active);

    layout({ width: 370 });

    expectInSight(active);
  });

  it('the tab itself becomes wider', () => {
    render(<Strip active={5} />);

    layout({ extra: 60 });

    expectInSight(5);
  });

  it('the person has scrolled the strip away: it stays there, until another tab is opened', () => {
    const { rerender } = render(<Strip active={5} />);
    personScrolls(400);
    personScrolls(0);

    layout({ width: 370 });
    expect(left).toBe(0);

    rerender(<Strip active={6} />);
    expectInSight(6);
    layout({ width: 300 });
    expectInSight(6);
  });

  it('a scroll that the browser corrected itself is not one of the person', () => {
    render(<Strip active={9} />);
    layout({ width: 370 });
    layout({ width: 900 });
    layout({ width: 370 });

    expectInSight(9);
  });

  it('under a press nothing moves; the tab is shown after its click', () => {
    vi.useFakeTimers();
    render(<Strip active={5} />);
    const before = left;
    fireEvent.pointerDown(screen.getByRole('tab', { name: '2' }));

    layout({ width: 370 });
    expect(left).toBe(before);

    fireEvent.pointerUp(screen.getByRole('tab', { name: '2' }));
    act(() => {
      vi.runAllTimers();
    });
    expectInSight(5);
  });

  it('of a tab wider than the strip the beginning is shown, however often the size changes', () => {
    render(<Strip active={5} />);
    for (const narrow of [90, 80, 90]) {
      layout({ width: narrow });
      expect(left).toBeLessThanOrEqual(500);
      expect(left).toBeGreaterThanOrEqual(500 - 28);
    }
  });
});
