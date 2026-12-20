import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { useState, type JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';

/**
 * ✎ DOCUX (UI review 27.11): the first characters typed right after Ctrl+K were lost — the palette chunk loads lazily, and the field
 * is not there yet. Now the launcher accumulates them while the palette field is not focused, and hands them to the field on focus (`takeTyped`).
 *
 * ⚠ The palette stub appears only after the test «finishes loading the chunk» (`release`) — like a real lazy `import()`.
 * Mutation: remove the accumulation listener in `SearchLauncher` — the field gets «» instead of «gas», the test is red.
 */
const gate = vi.hoisted(() => ({ release: null as (() => void) | null }));

let SearchLauncher: typeof import('@/features/search/SearchLauncher').SearchLauncher;

function StubPalette({ opened, takeTyped }: { opened: boolean; takeTyped?: () => string }): JSX.Element | null {
  const [value, setValue] = useState('');
  if (!opened) return null;
  return (
    <div role="dialog" aria-label="palette-stub">
      <input
        aria-label="palette-input"
        data-palette-input=""
        value={value}
        onChange={(event) => setValue(event.currentTarget.value)}
        onFocus={() => setValue((current) => current + (takeTyped?.() ?? ''))}
      />
    </div>
  );
}

beforeEach(async () => {
  vi.resetModules();
  gate.release = null;
  vi.doMock('@/features/search/DataSearchPalette', async () => {
    await new Promise<void>((resolve) => {
      gate.release = resolve;
    });
    return { DataSearchPalette: StubPalette };
  });
  ({ SearchLauncher } = await import('@/features/search/SearchLauncher'));
});

afterEach(() => cleanup());

describe('Ctrl+K: набране до появи поля не губиться', () => {
  it('символи (і Backspace) між Ctrl+K і фокусом поля потрапляють у поле; у сторінку — ні', async () => {
    const outside = vi.fn();
    render(
      <MantineProvider theme={testTheme}>
        <div onKeyDown={outside}>
          <button type="button">grid</button>
        </div>
        <SearchLauncher />
      </MantineProvider>,
    );
    const grid = screen.getByRole('button', { name: 'grid' });
    grid.focus();

    fireEvent.keyDown(window, { key: 'k', ctrlKey: true });
    for (const key of ['g', 'a', 'x', 'Backspace', 's']) fireEvent.keyDown(grid, { key });
    expect(outside).not.toHaveBeenCalled();

    // The chunk is «loading»: the module factory waits until the test releases it.
    await vi.waitFor(() => expect(gate.release).not.toBeNull());
    await act(async () => {
      gate.release?.();
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    const input = await screen.findByLabelText('palette-input');
    act(() => input.focus());

    expect((input as HTMLInputElement).value).toBe('gas');
    // Then characters go to the field the usual way — the accumulator does not intercept them.
    expect(fireEvent.keyDown(input, { key: 'x' })).toBe(true);
  });
});
