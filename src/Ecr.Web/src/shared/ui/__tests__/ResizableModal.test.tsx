import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, TextInput } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';
import { MinHeight, MinWidth, KeyStep, KeyStepLarge, storageKey } from '@/shared/ui/modalSize';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { useInResizableModal } from '@/shared/ui/resizableModalContext';

/**
 * A window for formulas and methodologies that can be expanded or dragged by the corner (P44).
 *
 * ⚠ The theme is real (`theme.ts`): the window takes the close button's `aria-label` and the transition
 * duration from it via `useProps('Modal')`; this cannot be checked on a bare theme.
 *
 * ⚠ jsdom has no layout: the window's `getBoundingClientRect()` gives zeros, so the first arrow step
 * pushes off from the minimum (`MinWidth × MinHeight`). The boundary arithmetic itself is in `modalSize.test.ts`.
 */

const Key = 'test.formula';

function GrowProbe(): JSX.Element {
  return <span data-testid="grow">{useInResizableModal() ? 'inside' : 'outside'}</span>;
}

function Host({
  initiallyOpen = true,
  autofocus = true,
}: {
  readonly initiallyOpen?: boolean;
  readonly autofocus?: boolean;
}): JSX.Element {
  const [opened, setOpened] = useState(initiallyOpen);

  return (
    <MantineProvider theme={withTestDefaults(theme)}>
      <button type="button" onClick={() => setOpened(true)}>
        Open
      </button>
      <ResizableModal sizeKey={Key} opened={opened} onClose={() => setOpened(false)} title="Formula" size="lg">
        {autofocus ? <TextInput label="Code" data-autofocus /> : <TextInput label="Code" />}
        <GrowProbe />
      </ResizableModal>
    </MantineProvider>
  );
}

function content(): HTMLElement {
  const dialog = screen.getByRole('dialog');
  const found = dialog.closest<HTMLElement>('[data-modal-content]') ?? dialog;
  return found;
}

function toggle(): HTMLElement {
  return screen.getByRole('button', { name: 'Full screen' });
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  try {
    globalThis.localStorage.clear();
  } catch {
    // See the test with the throwing storage.
  }
});

describe('ResizableModal: на весь екран', () => {
  it('кнопка перемикає повний екран, стан — в aria-pressed, назва діалогу не змінюється', async () => {
    render(<Host />);

    // ⛔ The button is NOT in the title: the dialog's accessible name stays the window title.
    expect(await screen.findByRole('dialog', { name: 'Formula' })).toBeDefined();
    expect(toggle().getAttribute('aria-pressed')).toBe('false');
    expect(content().getAttribute('data-rm-size')).toBe('normal');

    fireEvent.click(toggle());
    expect(toggle().getAttribute('aria-pressed')).toBe('true');
    expect(content().getAttribute('data-rm-size')).toBe('full');
    expect(content().hasAttribute('data-full-screen')).toBe(true);
    // There is nothing to drag the corner to in full screen.
    expect(screen.queryByRole('button', { name: 'Resize window' })).toBeNull();

    fireEvent.click(toggle());
    expect(toggle().getAttribute('aria-pressed')).toBe('false');
    expect(content().getAttribute('data-rm-size')).toBe('normal');
  });

  it('подвійний клік по заголовку робить те саме', async () => {
    render(<Host />);
    const title = await screen.findByRole('heading', { name: 'Formula' });

    fireEvent.doubleClick(title);
    expect(toggle().getAttribute('aria-pressed')).toBe('true');

    fireEvent.doubleClick(title);
    expect(toggle().getAttribute('aria-pressed')).toBe('false');
  });

  it('хрестик лишається з назвою з теми, Esc закриває вікно', async () => {
    render(<Host />);
    await screen.findByRole('dialog');

    expect(screen.getByRole('button', { name: 'Close' })).toBeDefined();

    fireEvent.keyDown(screen.getByLabelText('Code'), { key: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('вміст знає, що він у вікні зі змінним розміром (редактор виразу росте)', async () => {
    render(<Host />);
    expect((await screen.findByTestId('grow')).textContent).toBe('inside');
  });
});

describe('ResizableModal: початковий фокус — як до P44', () => {
  /**
   * ⛔ The «Full screen» button comes in the DOM before the close button, and the Mantine focus trap takes the first
   * tabbable node — without `tabIndex=-1` focus would move to it before the first interaction.
   * Mutation proof (manual): remove `tabIndex={armed || !trapsFocus ? 0 : -1}` — the first test is
   * red (focus on «Full screen»).
   */
  it('без data-autofocus фокус на хрестику, а не на «Full screen»', async () => {
    render(<Host autofocus={false} />);
    const close = await screen.findByRole('button', { name: 'Close' });

    await waitFor(() => expect(document.activeElement).toBe(close));
    // The trap's second attempt (it sets focus twice) also does not move to the button.
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(document.activeElement).toBe(close);
    expect(toggle().tabIndex).toBe(-1);
  });

  it('з data-autofocus фокус на позначеному полі', async () => {
    render(<Host />);
    const code = await screen.findByLabelText('Code');

    await waitFor(() => expect(document.activeElement).toBe(code));
  });

  it('після першої клавіші кнопка повертається в порядок Tab', async () => {
    render(<Host autofocus={false} />);
    const close = await screen.findByRole('button', { name: 'Close' });
    await waitFor(() => expect(document.activeElement).toBe(close));

    fireEvent.keyDown(close, { key: 'Shift' });
    expect(toggle().tabIndex).toBe(0);
  });
});

describe('ResizableModal: ручка розміру з клавіатури', () => {
  it('стрілки змінюють розмір у межах, Shift — крупніше', async () => {
    render(<Host />);
    await screen.findByRole('dialog');
    const handle = screen.getByRole('button', { name: 'Resize window' });

    // From jsdom's zero rectangle — the first step hits the minimum.
    fireEvent.keyDown(handle, { key: 'ArrowRight' });
    expect(content().getAttribute('data-rm-size')).toBe('custom');
    expect(content().getAttribute('data-rm-width')).toBe(String(MinWidth));
    expect(content().getAttribute('data-rm-height')).toBe(String(MinHeight));

    fireEvent.keyDown(handle, { key: 'ArrowRight' });
    expect(content().getAttribute('data-rm-width')).toBe(String(MinWidth + KeyStep));

    fireEvent.keyDown(handle, { key: 'ArrowDown', shiftKey: true });
    expect(content().getAttribute('data-rm-height')).toBe(String(MinHeight + KeyStepLarge));

    // It does not shrink below the minimum.
    for (let i = 0; i < 10; i += 1) fireEvent.keyDown(handle, { key: 'ArrowLeft', shiftKey: true });
    expect(content().getAttribute('data-rm-width')).toBe(String(MinWidth));
  });
});

describe('ResizableModal: пам’ять розміру', () => {
  it('розмір переживає закриття і повторне відкриття; «Згорнути» його стирає', async () => {
    render(<Host />);
    await screen.findByRole('dialog');

    fireEvent.click(toggle());
    expect(globalThis.localStorage.getItem(storageKey(Key))).toBe('{"mode":"full"}');

    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    fireEvent.click(screen.getByRole('button', { name: 'Open' }));
    await screen.findByRole('dialog');
    expect(toggle().getAttribute('aria-pressed')).toBe('true');

    fireEvent.click(toggle());
    expect(globalThis.localStorage.getItem(storageKey(Key))).toBeNull();
  });

  it('потягнутий розмір відновлюється при відкритті', async () => {
    globalThis.localStorage.setItem(storageKey(Key), JSON.stringify({ mode: 'custom', width: 700, height: 500 }));
    render(<Host />);
    await screen.findByRole('dialog');

    expect(content().getAttribute('data-rm-size')).toBe('custom');
    expect(content().getAttribute('data-rm-width')).toBe('700');
    expect(content().style.height).toBe('500px');
  });

  it('сховище, що кидає: вікно працює, розмір просто не запам’ятовується', async () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new DOMException('denied', 'SecurityError');
    });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('denied', 'SecurityError');
    });

    render(<Host />);
    await screen.findByRole('dialog');

    fireEvent.click(toggle());
    expect(toggle().getAttribute('aria-pressed')).toBe('true');

    fireEvent.keyDown(screen.getByLabelText('Code'), { key: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });
});
