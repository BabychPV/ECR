import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { createElement, type JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';

/**
 * The palette is not in the shell's static bundle (budget `D-132`).
 *
 * ⚠ How this is caught. The `vi.doMock` factory runs when the module is
 * IMPORTED for the first time. A static `import { DataSearchPalette }` in
 * `SearchLauncher.tsx` would evaluate it together with the launcher itself — before
 * the render — and the first check below would turn red. A lazy `import()`
 * evaluates it only on the first `Ctrl+K`.
 *
 * ⛔ Test order is not significant: `beforeEach` resets the module registry and the flag,
 * re-registers the stub (`vi.doMock`) and imports `SearchLauncher`, so
 * each test sees «palette not evaluated yet» (otherwise a shuffled run
 * `--sequence.shuffle` went red when the opening test ran before the checks of
 * «not evaluated yet»).
 */
const probe = vi.hoisted(() => ({ evaluated: false }));

let SearchLauncher: typeof import('@/features/search/SearchLauncher').SearchLauncher;

beforeEach(async () => {
  vi.resetModules();
  probe.evaluated = false;
  vi.doMock('@/features/search/DataSearchPalette', () => {
    probe.evaluated = true;

    return {
      DataSearchPalette: ({ opened }: { opened: boolean }): JSX.Element | null =>
        opened ? <div role="dialog" aria-label="palette-stub" /> : null,
    };
  });
  ({ SearchLauncher } = await import('@/features/search/SearchLauncher'));
});

afterEach(() => {
  cleanup();
});

function mount(extra?: JSX.Element): void {
  render(
    <MantineProvider theme={testTheme}>
      {extra}
      <SearchLauncher />
    </MantineProvider>,
  );
}

function pressCtrlK(target: Element | Window): boolean {
  // `fireEvent` returns false if someone called preventDefault.
  return fireEvent.keyDown(target, { key: 'k', code: 'KeyK', ctrlKey: true });
}

describe('вхід у палітру з оболонки', () => {
  it('кнопка пошуку має доступну назву й оголошує гарячу клавішу', () => {
    mount();

    const button = screen.getByRole('button', { name: /search\.open/ });
    expect(button.getAttribute('aria-keyshortcuts')).toBe('Control+K Meta+K');
    expect(probe.evaluated).toBe(false);
  });

  it.each([
    ['поле вводу сітки', createElement('revo-grid', { key: 'g' }, <input aria-label="cell" />)],
    [
      'комірка сітки без вводу',
      createElement('revo-grid', { key: 'c' }, <div aria-label="cell" tabIndex={0} />),
    ],
    ['contenteditable', <div key="e" aria-label="cell" contentEditable suppressContentEditableWarning />],
    ['редактор виразів', <div key="m" className="monaco-editor"><textarea aria-label="cell" /></div>],
    ['звичайне поле', <input key="i" aria-label="cell" />],
  ])('Ctrl+K у полі «%s» не перехоплюється', (_name, field) => {
    mount(field);

    const cell = screen.getByLabelText('cell');
    const notPrevented = pressCtrlK(cell);

    expect(notPrevented).toBe(true);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(probe.evaluated).toBe(false);
  });

  it('модуль палітри не обчислено до першого відкриття; Ctrl+K його довантажує', async () => {
    mount();
    expect(probe.evaluated).toBe(false);

    const notPrevented = pressCtrlK(document.body);

    expect(notPrevented).toBe(false);
    expect(await screen.findByRole('dialog', { name: 'palette-stub' })).toBeTruthy();
    expect(probe.evaluated).toBe(true);
  });

  it('⌘K на macOS і кирилична розкладка (key «л», code KeyK) теж відкривають', async () => {
    mount();
    fireEvent.keyDown(document.body, { key: 'л', code: 'KeyK', metaKey: true });

    expect(await screen.findByRole('dialog', { name: 'palette-stub' })).toBeTruthy();
  });
});
