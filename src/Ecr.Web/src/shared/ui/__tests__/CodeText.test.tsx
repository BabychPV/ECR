import type { ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { CodeText } from '@/shared/ui/CodeText';
import { showApiError, showDone } from '@/shared/ui/notify';

/**
 * `UI-04`: code in monospace; as a block — with copying.
 *
 * ⚠ Toasts are substituted, because the subject of the check is the component's DECISION (succeeded /
 * failed), not how Mantine draws a notification.
 */
vi.mock('@/shared/ui/notify', () => ({
  showDone: vi.fn(),
  showApiError: vi.fn(),
}));

/**
 * ⚠ The content is mounted into its own probe node: `MantineProvider` puts alongside it
 * a `<style>` with the entire theme, and `container.textContent` then contains
 * twenty kilobytes of CSS, not the component's text.
 */
function show(node: ReactNode): HTMLElement {
  const { container } = render(
    <MantineProvider theme={theme}>
      <div data-probe="">{node}</div>
    </MantineProvider>,
  );

  const probe = container.querySelector<HTMLElement>('[data-probe]');
  if (probe === null) throw new Error('пробний вузол не змонтувався');

  return probe;
}

/**
 * Click on the button.
 *
 * ⛔ `fireEvent`, not `userEvent.setup()`: the latter REPLACES
 * `navigator.clipboard` with its own stub during setup
 * (`attachClipboardStubToView`), i.e. it would wipe out exactly what this file
 * controls — and the «no clipboard» check would be checking the library's stub.
 */
function click(name: string): void {
  fireEvent.click(screen.getByRole('button', { name }));
}

/** Sets (or removes) the clipboard — jsdom has none at all. */
function setClipboard(value: Clipboard | undefined): void {
  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    writable: true,
    value,
  });
}

beforeEach(() => {
  vi.mocked(showDone).mockClear();
  vi.mocked(showApiError).mockClear();
});

afterEach(() => {
  cleanup();
  setClipboard(undefined);
});

describe('CodeText малює код', () => {
  it('рядковий варіант — <code>, без кнопки', () => {
    const container = show(<CodeText>Document.Approve</CodeText>);

    expect(screen.getByText('Document.Approve').tagName.toLowerCase()).toBe('code');
    expect(container.querySelector('button')).toBeNull();
  });

  it('блоковий варіант — <pre> і кнопка копіювання з доступним іменем', () => {
    const container = show(<CodeText block>SUM(B2:B12)</CodeText>);

    expect(container.querySelector('pre')).not.toBeNull();
    expect(screen.getByRole('button', { name: 'Copy' })).toBeDefined();
  });

  it('підпис кнопки — проп: рядків у каталозі під нього немає', () => {
    show(
      <CodeText block copyLabel="Копіювати">
        SUM(B2:B12)
      </CodeText>,
    );

    expect(screen.getByRole('button', { name: 'Копіювати' })).toBeDefined();
  });
});

describe('D15-06: порожній код не малюється', () => {
  it.each(['', '   ', '\n\t'])('код «%s» не лишає ні рамки, ні кнопки', (value) => {
    const container = show(<CodeText block>{value}</CodeText>);

    expect(container.textContent).toBe('');
    expect(container.querySelector('code')).toBeNull();
    expect(container.querySelector('button')).toBeNull();
  });
});

describe('копіювання', () => {
  it('кладе в буфер саме текст коду і підтверджує тостом', async () => {
    const writeText = vi.fn<(text: string) => Promise<void>>().mockResolvedValue(undefined);
    setClipboard({ writeText } as unknown as Clipboard);

    show(<CodeText block>SUM(B2:B12)</CodeText>);

    click('Copy');

    await waitFor(() => {
      expect(writeText).toHaveBeenCalledWith('SUM(B2:B12)');
    });
    expect(vi.mocked(showDone)).toHaveBeenCalledTimes(1);
    expect(vi.mocked(showApiError)).not.toHaveBeenCalled();
  });

  /*
   * ⛔ This is the main case, not an extra one. `navigator.clipboard` is absent
   * in an insecure context (`http://` not on `localhost`) — i.e. exactly where
   * the application lives in a corporate network. Without `try`/`catch` the access to
   * `undefined.writeText` throws from the event handler, and React 19 tears down the SCREEN
   * together with unsaved edits.
   *
   * ⚠ The clipboard here is not a «mock that rejects», but ABSENT — this is exactly what
   * a real failure looks like. A stub with `mockRejectedValue` would check a different path:
   * it catches the rejection itself and goes green regardless of the `catch` in the component.
   */
  it('буфера немає — сторінка ЖИВА, причина названа тостом', async () => {
    setClipboard(undefined);

    show(<CodeText block>SUM(B2:B12)</CodeText>);

    click('Copy');

    await waitFor(() => {
      expect(vi.mocked(showApiError)).toHaveBeenCalledTimes(1);
    });

    expect(vi.mocked(showDone)).not.toHaveBeenCalled();

    // The page is in place: the code and the button did not go anywhere.
    expect(screen.getByText('SUM(B2:B12)')).toBeDefined();
    expect(screen.getByRole('button', { name: 'Copy' })).toBeDefined();
  });

  it('буфер відмовив правами — та сама гілка, причина від браузера', async () => {
    const writeText = vi
      .fn<(text: string) => Promise<void>>()
      .mockRejectedValue(new Error('Write permission denied'));
    setClipboard({ writeText } as unknown as Clipboard);

    show(<CodeText block>SUM(B2:B12)</CodeText>);

    click('Copy');

    await waitFor(() => {
      expect(vi.mocked(showApiError)).toHaveBeenCalledTimes(1);
    });

    // ⚠ Exactly the browser's text, not «failed»: `FR-14.24`.
    expect(vi.mocked(showApiError).mock.calls[0]?.[0]).toBeInstanceOf(Error);
    expect(vi.mocked(showDone)).not.toHaveBeenCalled();
  });
});
