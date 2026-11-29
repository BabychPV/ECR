import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import {
  InspectorDefaultWidth,
  InspectorMinWidth,
  InspectorResizeHandle,
  InspectorWidthKey,
  InspectorWidthStep,
  clampInspectorWidth,
  inspectorMaxWidth,
} from '../InspectorResizeHandle';

/**
 * ✎ integ-ux-inspector-textsize-required AC-0 (людина 29.11: «потрібно, щоб ця область зсувалася по горизонталі»):
 * інспектор розширюється перетягуванням лівого краю (і стрілками), у межах [мін.; 60 % вікна], ширина запам'ятовується.
 * Без фіксу червоні: ручки не було, ширина — фіксовані 320px.
 */
const width = (): string => document.documentElement.style.getPropertyValue('--ecr-insp-width');

// jsdom не має PointerEvent: без нього `fireEvent.pointer*` губить `button` і `clientX`.
class TestPointerEvent extends MouseEvent {
  readonly pointerId: number;

  constructor(type: string, init: PointerEventInit = {}) {
    super(type, init);
    this.pointerId = init.pointerId ?? 0;
  }
}

beforeEach(() => {
  if (!('PointerEvent' in window)) Object.defineProperty(window, 'PointerEvent', { configurable: true, value: TestPointerEvent });
  window.localStorage.clear();
  document.documentElement.style.removeProperty('--ecr-insp-width');
  Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 });
});

afterEach(cleanup);

describe('InspectorResizeHandle', () => {
  it('за замовчуванням 320px; перетягування лівого краю — ширше, і ширина запам\'ятовується', () => {
    render(<InspectorResizeHandle />);
    const handle = screen.getByRole('separator');
    expect(width()).toBe(`${String(InspectorDefaultWidth)}px`);

    fireEvent.pointerDown(handle, { button: 0, pointerId: 1, clientX: 1440 - 320 });
    fireEvent.pointerMove(handle, { pointerId: 1, clientX: 1440 - 500 });
    expect(width()).toBe('500px');
    fireEvent.pointerUp(handle, { pointerId: 1, clientX: 1440 - 520 });
    expect(width()).toBe('520px');
    expect(window.localStorage.getItem(InspectorWidthKey)).toBe('520');
    expect(handle.getAttribute('aria-valuenow')).toBe('520');
  });

  it('наступне відкриття — запам\'ятована ширина; межі: мінімум і 60 % вікна', () => {
    window.localStorage.setItem(InspectorWidthKey, '600');
    render(<InspectorResizeHandle />);
    expect(width()).toBe('600px');

    const handle = screen.getByRole('separator');
    fireEvent.pointerDown(handle, { button: 0, pointerId: 1, clientX: 800 });
    fireEvent.pointerUp(handle, { pointerId: 1, clientX: 10 });
    expect(width()).toBe(`${String(inspectorMaxWidth(1440))}px`);
    fireEvent.pointerDown(handle, { button: 0, pointerId: 1, clientX: 800 });
    fireEvent.pointerUp(handle, { pointerId: 1, clientX: 1439 });
    expect(width()).toBe(`${String(InspectorMinWidth)}px`);
  });

  it('клавіатура: ← ширше, → вужче, Home — мінімум (separator із aria-valuemin/max/now)', () => {
    render(<InspectorResizeHandle />);
    const handle = screen.getByRole('separator');
    expect(handle.getAttribute('aria-orientation')).toBe('vertical');
    expect(handle.getAttribute('tabindex')).toBe('0');

    fireEvent.keyDown(handle, { key: 'ArrowLeft' });
    expect(width()).toBe(`${String(InspectorDefaultWidth + InspectorWidthStep)}px`);
    fireEvent.keyDown(handle, { key: 'ArrowRight' });
    fireEvent.keyDown(handle, { key: 'ArrowRight' });
    expect(width()).toBe(`${String(InspectorDefaultWidth - InspectorWidthStep)}px`);
    fireEvent.keyDown(handle, { key: 'Home' });
    expect(width()).toBe(`${String(InspectorMinWidth)}px`);
    expect(window.localStorage.getItem(InspectorWidthKey)).toBe(String(InspectorMinWidth));
  });

  it('clampInspectorWidth: сміття в сховищі — 320px; вузьке вікно — не менше мінімуму', () => {
    expect(clampInspectorWidth(Number.NaN, 1440)).toBe(InspectorDefaultWidth);
    expect(clampInspectorWidth(900, 400)).toBe(InspectorMinWidth);
  });
});
