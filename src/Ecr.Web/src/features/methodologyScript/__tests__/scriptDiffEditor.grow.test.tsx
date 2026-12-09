import { render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { MantineProvider } from '@mantine/core';
import { ResizableModalContext } from '@/shared/ui/resizableModalContext';
import { ScriptDiffEditor } from '../ScriptDiffEditor';

// Monaco у jsdom не потрібен: перевіряється лише розмітка вузла-хоста (завантаження редактора імітує збій).
vi.mock('@/features/expressions/monaco', () => {
  throw new Error('no monaco in jsdom');
});
vi.mock('monaco-editor/editor/editor.api', () => {
  throw new Error('no monaco in jsdom');
});

function host(inModal: boolean): HTMLElement {
  render(
    <MantineProvider>
      <ResizableModalContext.Provider value={inModal}>
        <ScriptDiffEditor original="a" modified="b" ariaLabel="diff" />
      </ResizableModalContext.Provider>
    </MantineProvider>,
  );
  return screen.getByTestId('script-diff-editor');
}

describe('ScriptDiffEditor: висота у вікні, що змінює розмір', () => {
  it('у ResizableModal росте з вікном (flex), а не лишається 420 px', () => {
    const el = host(true);
    expect(el.hasAttribute('data-rm-grow')).toBe(true);
    expect(el.style.flex).toContain('1 1 0');
    expect(el.style.minHeight).toBe('420px');
  });

  it('поза вікном лишається заданої висоти', () => {
    const el = host(false);
    expect(el.hasAttribute('data-rm-grow')).toBe(false);
  });
});
