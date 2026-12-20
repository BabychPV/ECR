import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { Button, MantineProvider } from '@mantine/core';
import type { JSX, ReactNode } from 'react';
import { dialogPrimary, isSubmitEnter } from '@/shared/ui/dialogEnter';

/** Which button `Enter` presses in a dialog (`dialogEnter.ts`, tester G1 06.12). */

function mount(node: ReactNode): JSX.Element {
  return (
    <MantineProvider>
      <div data-testid="root">{node}</div>
    </MantineProvider>
  );
}

function root(): HTMLElement {
  return screen.getByTestId('root');
}

afterEach(() => {
  cleanup();
});

describe('dialogPrimary', () => {
  it('остання заповнена кнопка, а не «Cancel»', () => {
    render(
      mount(
        <>
          <Button variant="default">Cancel</Button>
          <Button>Save</Button>
        </>,
      ),
    );
    expect(dialogPrimary(root())?.textContent).toBe('Save');
  });

  it('позначка data-dialog-primary важить більше за порядок', () => {
    render(
      mount(
        <>
          <Button data-dialog-primary>Next</Button>
          <Button>Other</Button>
        </>,
      ),
    );
    expect(dialogPrimary(root())?.textContent).toBe('Next');
  });

  it('небезпечна (statusError) без позначки — не основна; вимкнена — теж ні', () => {
    render(
      mount(
        <>
          <Button variant="default">Cancel</Button>
          <Button color="statusError">Delete</Button>
        </>,
      ),
    );
    expect(dialogPrimary(root())).toBeNull();

    cleanup();
    render(mount(<Button disabled>Save</Button>));
    expect(dialogPrimary(root())).toBeNull();
  });
});

describe('dialogPrimary — ✎ fx-dialogs-lows AC-1', () => {
  it('небезпечна кнопка НІКОЛИ не основна — навіть із явною позначкою data-dialog-primary', () => {
    render(
      mount(
        <>
          <Button variant="default">Cancel</Button>
          <Button color="statusError" data-dialog-primary>
            Delete
          </Button>
        </>,
      ),
    );
    expect(dialogPrimary(root())).toBeNull();
  });

  it('без позначки кілька заповнених кнопок — неоднозначно, Enter нічого не натискає (не «остання filled»)', () => {
    render(
      mount(
        <>
          <Button variant="default">Cancel</Button>
          <Button>Add another</Button>
          <Button>Save</Button>
        </>,
      ),
    );
    expect(dialogPrimary(root())).toBeNull();
  });

  it('позначена серед кількох заповнених — вона', () => {
    render(
      mount(
        <>
          <Button>Add another</Button>
          <Button data-dialog-primary>Save</Button>
        </>,
      ),
    );
    expect(dialogPrimary(root())?.textContent).toBe('Save');
  });
});

describe('isSubmitEnter', () => {
  it('Enter під час набору IME (isComposing) не сабмітить', () => {
    const text = document.createElement('input');
    const composing = {
      key: 'Enter', shiftKey: false, altKey: false, metaKey: false, ctrlKey: false, defaultPrevented: false, target: text,
      nativeEvent: { isComposing: true },
    };
    expect(isSubmitEnter(composing)).toBe(false);
    expect(isSubmitEnter({ ...composing, nativeEvent: { isComposing: false } })).toBe(true);
  });

  const event = (target: HTMLElement, extra: Partial<{ ctrlKey: boolean; shiftKey: boolean }> = {}) => ({
    key: 'Enter',
    shiftKey: false,
    altKey: false,
    metaKey: false,
    ctrlKey: false,
    defaultPrevented: false,
    target,
    ...extra,
  });

  it('текстове поле — так; поле-список (combobox), прапорець, кнопка — ні', () => {
    const text = document.createElement('input');
    const combo = document.createElement('input');
    combo.setAttribute('role', 'combobox');
    const box = document.createElement('input');
    box.type = 'checkbox';
    const button = document.createElement('button');

    expect(isSubmitEnter(event(text))).toBe(true);
    expect(isSubmitEnter(event(combo))).toBe(false);
    expect(isSubmitEnter(event(box))).toBe(false);
    expect(isSubmitEnter(event(button))).toBe(false);
    expect(isSubmitEnter(event(text, { shiftKey: true }))).toBe(false);
  });

  it('textarea — лише Ctrl+Enter', () => {
    const area = document.createElement('textarea');
    expect(isSubmitEnter(event(area))).toBe(false);
    expect(isSubmitEnter(event(area, { ctrlKey: true }))).toBe(true);
  });
});
