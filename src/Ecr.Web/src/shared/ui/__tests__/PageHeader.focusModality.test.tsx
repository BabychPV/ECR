import { describe, it, expect, vi, afterEach } from 'vitest';
import { fireEvent, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { PageHeader } from '@/shared/ui/PageHeader';

/**
 * `X-37`: the page heading receives focus programmatically, and Chromium drew it
 * a `:focus-visible` frame after a mouse navigation or opening an address.
 *
 * ⚠ jsdom does not compute `:focus-visible`, so what is proven is the component's decision -
 * with which `focusVisible` it requests focus. The browser behaviour on this
 * parameter was verified live (Chromium, `/admin/*`, 1280 and 1920).
 */

afterEach(() => {
  vi.restoreAllMocks();
});

function mountAndCaptureFocus(): FocusOptions | undefined {
  const focus = vi.spyOn(HTMLElement.prototype, 'focus');

  render(
    <MantineProvider>
      <MemoryRouter>
        <PageHeader title="Periods" />
      </MemoryRouter>
    </MantineProvider>,
  );

  const call = focus.mock.calls.at(-1);
  expect(call, 'заголовок має отримати фокус при монтуванні').toBeDefined();

  return call?.[0];
}

describe('PageHeader: видимість програмного фокуса за модальністю', () => {
  it('після миші — фокус переїжджає, але без рамки', () => {
    fireEvent.pointerDown(document.body);

    // ⛔ The mutation "`focus()` without the parameter" (old behaviour) gives `undefined` -
    // the decision is handed back to the browser heuristic.
    expect(mountAndCaptureFocus()).toEqual({ focusVisible: false, preventScroll: true });
  });

  it('після клавіатури — рамка лишається: людина бачить, звідки продовжиться Tab', () => {
    fireEvent.keyDown(document.body, { key: 'Enter' });

    // ⛔ The mutation "always `focusVisible: false`" goes red here.
    expect(mountAndCaptureFocus()).toEqual({ focusVisible: true, preventScroll: true });
  });
});

describe('PageHeader: рамка програмного фокуса знімається й там, де браузер ігнорує focusVisible', () => {
  it('після миші — заголовок без рамки, доки не втратить фокус', () => {
    fireEvent.pointerDown(document.body);

    render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Jobs" />
        </MemoryRouter>
      </MantineProvider>,
    );

    const heading = document.querySelector('h1') as HTMLElement;

    // ⛔ The mutation "without `quietFocus`" leaves the browser outline (live - Chromium).
    expect(heading.style.outline).toBe('none');

    fireEvent.blur(heading);
    expect(heading.style.outline).toBe('');
  });

  it('після клавіатури — власний стиль рамки не знімає', () => {
    fireEvent.keyDown(document.body, { key: 'Tab' });

    render(
      <MantineProvider>
        <MemoryRouter>
          <PageHeader title="Jobs" />
        </MemoryRouter>
      </MantineProvider>,
    );

    expect((document.querySelector('h1') as HTMLElement).style.outline).toBe('');
  });
});