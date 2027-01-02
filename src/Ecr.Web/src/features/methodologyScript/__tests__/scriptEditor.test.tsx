import { act, screen, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { renderWithMantine } from '@/test/render';
import type { ScriptCatalogueEntry } from '../scriptCatalogue';
import { ScriptEditor } from '../ScriptEditor';

/*
 * Fake Monaco: checks the lifecycle and value synchronization, not rendering.
 */

interface FakeEditor {
  doc: string;
  setValue: ReturnType<typeof vi.fn>;
  dispose: ReturnType<typeof vi.fn>;
  fire: (text: string) => void;
  happens: (name: 'key' | 'mouse' | 'focus' | 'blur', event?: unknown) => void;
  updateOptions: ReturnType<typeof vi.fn>;
}

interface Suggestion {
  readonly label: string | { readonly label: string; readonly detail: string };
  readonly insertText: string;
  readonly tags?: readonly number[];
}

interface FakeState {
  editors: unknown[];
  completion: unknown;
  hover: unknown;
  /** Monaco's memory of the card, one for all editors. */
  card: { shown: boolean; _isDetailsVisible: () => boolean; _setDetailsVisible: (value: boolean) => void };
}

const state = vi.hoisted((): FakeState => {
  const card: FakeState['card'] = {
    shown: false,
    _isDetailsVisible: () => card.shown,
    _setDetailsVisible: (value) => {
      card.shown = value;
    },
  };
  return { editors: [], completion: undefined, hover: undefined, card };
});

vi.mock('@/features/expressions/monaco', () => ({
  prepare: () => undefined,
  LightTheme: 'light',
  DarkTheme: 'dark',
}));

vi.mock('monaco-editor/editor/editor.api', () => {
  const model = { uri: { toString: () => 'inmemory://model/1' }, getOffsetAt: () => 0 };
  return {
    KeyMod: { CtrlCmd: 1 },
    KeyCode: { KeyS: 2, Escape: 9 },
    MarkerSeverity: { Error: 8 },
    languages: {
      register: () => undefined,
      setLanguageConfiguration: () => undefined,
      setMonarchTokensProvider: () => undefined,
      CompletionItemKind: { Module: 8, Snippet: 27, Keyword: 17, Field: 3, Constant: 14, Variable: 4, Function: 1, Property: 9 },
      CompletionItemTag: { Deprecated: 1 },
      CompletionItemInsertTextRule: { InsertAsSnippet: 4 },
      registerCompletionItemProvider: (_language: string, provider: unknown) => {
        state.completion = provider;
      },
      registerHoverProvider: (_language: string, provider: unknown) => {
        state.hover = provider;
      },
    },
    editor: {
      setTheme: () => undefined,
      setModelMarkers: () => undefined,
      create: (_host: unknown, options: { value: string }) => {
        const contentListeners: (() => void)[] = [];
        const on: Record<string, ((event?: unknown) => void)[]> = { key: [], mouse: [], focus: [], blur: [] };
        const listen = (name: string) => (listener: (event?: unknown) => void) => on[name]?.push(listener);
        const created = {
          doc: options.value,
          getValue: () => created.doc,
          setValue: vi.fn((text: string) => {
            created.doc = text;
            for (const listener of contentListeners) listener();
          }),
          getModel: () => model,
          getPosition: () => ({ lineNumber: 1, column: 1 }),
          onDidDispose: () => undefined,
          onDidChangeModelContent: (listener: () => void) => contentListeners.push(listener),
          onDidChangeCursorPosition: () => undefined,
          addCommand: () => undefined,
          onKeyDown: listen('key'),
          onMouseDown: listen('mouse'),
          onDidFocusEditorWidget: listen('focus'),
          onDidBlurEditorWidget: listen('blur'),
          getContribution: () => ({ widget: { value: state.card } }),
          happens: (name: string, event?: unknown) => {
            for (const listener of on[name] ?? []) listener(event);
          },
          updateOptions: vi.fn(),
          dispose: vi.fn(),
          fire: (text: string) => {
            created.doc = text;
            for (const listener of contentListeners) listener();
          },
        };
        state.editors.push(created);
        return created;
      },
    },
  };
});

const fakeModel = {
  uri: { toString: () => 'inmemory://model/1' },
  isDisposed: () => false,
  getOffsetAt: (position: { column: number }) => position.column - 1,
  getValue: () => 'LAN',
  getWordUntilPosition: () => ({ word: 'LAN', startColumn: 1, endColumn: 4 }),
  getPositionAt: (offset: number) => ({ lineNumber: 1, column: offset + 1 }),
};

const editors = (): FakeEditor[] => state.editors as FakeEditor[];

function props(value: string, onChange: (text: string) => void) {
  return { value, onChange, diagnostics: [], completion: () => ({ outline: null, tables: [], functions: [] }), ariaLabel: 'script' } as const;
}

describe('F13: ScriptEditor — синхронізація значення і прибирання', () => {
  beforeEach(() => {
    state.editors = [];
  });

  it('відлуння власного набору (value відстає від друку) не стирає набране', async () => {
    const onChange = vi.fn();
    const view = renderWithMantine(<ScriptEditor {...props('a', onChange)} />);
    await waitFor(() => {
      expect(editors()).toHaveLength(1);
    });
    const editor = editors()[0] as FakeEditor;

    // two characters typed while the parent is still rendering the first
    act(() => {
      editor.fire('ab');
      editor.fire('abc');
    });
    view.rerender(<ScriptEditor {...props('ab', onChange)} />);
    expect(editor.doc).toBe('abc');
    expect(editor.setValue).not.toHaveBeenCalled();

    view.rerender(<ScriptEditor {...props('abc', onChange)} />);
    expect(editor.doc).toBe('abc');
  });

  it('значення ззовні (перезавантаження) потрапляє в редактор', async () => {
    const onChange = vi.fn();
    const view = renderWithMantine(<ScriptEditor {...props('a', onChange)} />);
    await waitFor(() => {
      expect(editors()).toHaveLength(1);
    });
    const editor = editors()[0] as FakeEditor;

    act(() => {
      editor.fire('ab');
    });
    view.rerender(<ScriptEditor {...props('ab', onChange)} />);
    view.rerender(<ScriptEditor {...props('з сервера', onChange)} />);
    expect(editor.doc).toBe('з сервера');
  });

  it('unmount знищує редактор; створення, що не встигло, не лишає редактора', async () => {
    const view = renderWithMantine(<ScriptEditor {...props('a', vi.fn())} />);
    await waitFor(() => {
      expect(editors()).toHaveLength(1);
    });
    view.unmount();
    expect((editors()[0] as FakeEditor).dispose).toHaveBeenCalledTimes(1);

    const early = renderWithMantine(<ScriptEditor {...props('b', vi.fn())} />);
    early.unmount();
    await new Promise((done) => setTimeout(done, 30));
    expect(editors()).toHaveLength(1);
    expect(screen.queryByTestId('script-editor')).toBeNull();
  });
});

describe('F400: ScriptEditor - the list, the card and the keyboard', () => {
  const Land = {
    address: 'template/DEMO/S/LAN_1', owner: null, registryCode: null, kind: 'table', code: 'LAN_1', names: { en: 'Land fuel' }, grain: 'tableRow', time: 'month', use: null, whyNot: null, fields: [],
  } as const;

  beforeEach(() => {
    state.editors = [];
    state.card.shown = false;
  });

  async function opened(catalogue: readonly ScriptCatalogueEntry[] = [Land]): Promise<FakeEditor> {
    renderWithMantine(
      <ScriptEditor {...props('LAN', vi.fn())} completion={() => ({ outline: null, tables: [], functions: [], catalogue })} />,
    );
    await waitFor(() => {
      expect(editors()).toHaveLength(1);
    });
    return editors()[0] as FakeEditor;
  }

  it('what cannot be used is marked and leaves the typed text as it is', async () => {
    await opened();
    const { suggestions } = await (
      state.completion as { provideCompletionItems: (model: unknown, position: unknown) => Promise<{ suggestions: Suggestion[] }> }
    ).provideCompletionItems(
      fakeModel,
      { lineNumber: 1, column: 4 },
    );
    const land = suggestions.find((s) => typeof s.label === 'object' && s.label.label === 'LAN_1');
    expect(land).toMatchObject({ label: { detail: '  Land fuel' }, insertText: 'LAN', tags: [1] });
  });

  it.each([
    ['REGCOUNT("Demo la', 11],
    ["REGCOUNT('Demo la", 11],
    ['REGCOUNT("', 11],
  ])('in a literal the whole beginning of the name is replaced, not its last word: %s', async (typed, startColumn) => {
    await opened([{ ...Land, kind: 'registry', code: 'Demo lakes', registryCode: 'Demo lakes' }]);
    const { suggestions } = await (
      state.completion as { provideCompletionItems: (model: unknown, position: unknown) => Promise<{ suggestions: { range: unknown }[] }> }
    ).provideCompletionItems(
      { ...fakeModel, getValue: () => typed, getWordUntilPosition: () => ({ word: 'la', startColumn: typed.length - 1, endColumn: typed.length + 1 }) },
      { lineNumber: 1, column: typed.length + 1 },
    );
    expect(suggestions.map((s) => s.range)).toEqual([{ startLineNumber: 1, endLineNumber: 1, startColumn, endColumn: typed.length + 1 }]);
  });

  it('the mouse over a name gets its card, over an unknown word nothing', async () => {
    await opened();
    const { provideHover } = state.hover as {
      provideHover: (model: unknown, position: unknown) => Promise<{ range: unknown; contents: { value: string }[] } | null>;
    };
    const hover = await provideHover({ ...fakeModel, getValue: () => 'LAN_1' }, { lineNumber: 1, column: 2 });
    expect(hover?.range).toEqual({ startLineNumber: 1, startColumn: 1, endLineNumber: 1, endColumn: 6 });
    expect(hover?.contents[0]?.value).toContain('Land fuel');
    expect(await provideHover({ ...fakeModel, getValue: () => 'LAN_2' }, { lineNumber: 1, column: 2 })).toBeNull();
  });

  it('after Escape Tab leaves the editor, until something is typed', async () => {
    const editor = await opened();
    editor.updateOptions.mockClear();
    editor.happens('key', { keyCode: 2 });
    expect(editor.updateOptions).not.toHaveBeenCalled();
    editor.happens('key', { keyCode: 9 });
    expect(editor.updateOptions).toHaveBeenLastCalledWith({ tabFocusMode: true });
    act(() => {
      editor.fire('LANd');
    });
    expect(editor.updateOptions).toHaveBeenLastCalledWith({ tabFocusMode: false });
  });

  it('the card is shown here from the first time, a hidden one stays hidden, and other editors keep their own choice', async () => {
    const editor = await opened();
    editor.happens('focus');
    expect(state.card.shown).toBe(true);
    state.card.shown = false;
    editor.happens('blur');

    state.card.shown = true;
    editor.happens('focus');
    expect(state.card.shown).toBe(false);
    editor.happens('blur');
    expect(state.card.shown).toBe(true);
  });

  it('the keys are written under the editor', async () => {
    await opened();
    expect(screen.getByTestId('script-editor-keys').textContent).not.toBe('');
  });
});
