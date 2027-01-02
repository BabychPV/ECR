import { useImperativeHandle, type Ref } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, configure, fireEvent, screen, waitFor } from '@testing-library/react';
import { Route, Routes } from 'react-router-dom';
import { MethodologyScriptPage } from '@/pages/admin/MethodologyScriptPage';
import { scriptKeys } from '@/features/methodologyScript/scriptQueryKeys';
import { ScriptChangedMessageKey } from '@/features/methodologyScript/scriptEditorState';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * F13c: script editor page.
 *  • «Reload» returns the server text even with IDENTICAL data, and leaves no flag that would allow
 *    the next background refresh to overwrite what was typed;
 *  • «read-only» mode (published version; user without edit right) — the editor is not editable, the buttons
 *    «Save» and «Edit as table» are absent;
 *  • «Apply» in the table dialog inserts a literal with comments and `1.0` WITHOUT the server `format-const`.
 */

interface EditorProps {
  readonly value: string;
  readonly onChange: (value: string) => void;
  readonly readOnly?: boolean;
  readonly ariaLabel: string;
  readonly ref?: Ref<unknown>;
  readonly completion: () => { readonly catalogue?: readonly { readonly code: string }[] };
}

let cursorAt = 0;
let offered: () => readonly string[] = () => [];

vi.mock('@/features/methodologyScript/ScriptEditor', () => ({
  ScriptEditor: function MockEditor(props: EditorProps) {
    offered = () => (props.completion().catalogue ?? []).map((entry) => entry.code);
    useImperativeHandle(props.ref, () => ({
      reveal: () => undefined,
      cursorOffset: () => cursorAt,
      replaceRange: (start: number, end: number, text: string) => {
        props.onChange(props.value.slice(0, start) + text + props.value.slice(end));
      },
    }));

    return (
      <textarea
        aria-label={props.ariaLabel}
        value={props.value}
        readOnly={props.readOnly === true}
        onChange={(event) => {
          props.onChange(event.currentTarget.value);
        }}
      />
    );
  },
}));
vi.mock('@/features/methodologyScript/ScriptPreviewPanel', () => ({ ScriptPreviewPanel: () => null }));
vi.mock('@/features/methodologyScript/ScriptTestsPanel', () => ({ ScriptTestsPanel: () => null }));
vi.mock('@/features/methodologyScript/ScriptOutlinePanel', () => ({ ScriptOutlinePanel: () => null }));
vi.mock('@/features/methodologyScript/ScriptCompareModal', () => ({ ScriptCompareModal: () => null }));
vi.mock('@/features/methodologies/MethodologyContentPanels', () => ({
  MethodologyRequiredInputsPanel: () => null,
}));

const ServerText = 'var server = 1;';
const Hash = 'h1';

interface Setup {
  readonly permissions?: string[];
  readonly status?: string;
  readonly isEditable?: boolean;
  readonly isDraft?: boolean;
  readonly text?: string;
  readonly level?: string;
}

function server(setup: Setup = {}): {
  readonly sent: string[];
  readonly release: () => void;
  readonly scriptGets: () => number;
  readonly catalogueGets: () => number;
} {
  let scriptGets = 0;
  let catalogueGets = 0;
  const version = {
    id: 12,
    versionNumber: '2.0',
    engine: 'Script',
    status: setup.status ?? 'Draft',
    isEditable: setup.isEditable ?? true,
    effectiveFrom: null,
    numericMode: 'Strict',
    calendarMode: 'Actual',
    traceLevel: 'Off',
    createdByUserId: 1,
    level: setup.level ?? 'Configuration',
  };
  const outline = {
    tables: [], inputs: [], outputs: [], substances: [], imports: [], constants: [], functions: [], variables: [],
  };

  const held = holdWrites({
    read: (url) => {
      if (url.endsWith('/api/v1/me')) {
        return {
          userId: 1,
          userName: 'tester',
          language: 'en',
          permissions: setup.permissions ?? ['Calculation.EditFormula', 'Calculation.View'],
          isSimulation: false,
          denies: [],
          grants: {},
          mustChangePassword: false,
          simulatedForUserId: null,
        };
      }
      if (url.endsWith('/api/v1/methodologies/1/versions')) return [version];
      if (url.endsWith('/api/v1/methodologies')) {
        return [{ id: 1, code: 'M1', nameL10n: { values: { en: 'Method' } } }];
      }
      if (url.endsWith('/api/v1/catalogue')) {
        catalogueGets++;
        const names = { en: 'Wells' };
        const use = { state: 'yes', insert: 'REGCOUNT("MADE_TODAY", true)', reason: null };
        return {
          items: [{ address: 'registry/MADE_TODAY', kind: 'registry', code: 'MADE_TODAY', names, ownerNames: null, grain: 'entry', time: 'none', registryCode: 'MADE_TODAY', script: use, dataset: use }],
          nextCursor: null, total: 1, notShown: 0, incomplete: false,
        };
      }
      if (url.endsWith('/versions/12/script')) {
        scriptGets++;
        return {
          diagnostics: [], engine: 'Script', hash: Hash, isDraft: setup.isDraft ?? true, outline,
          text: setup.text ?? ServerText,
        };
      }
      if (url.endsWith('/versions/12/script/validate')) return { diagnostics: [], outline, kind: null };

      return [];
    },
    write: (method, url) => {
      if (method === 'PUT' && url.endsWith('/versions/12/script')) {
        return {
          status: 409,
          body: { title: 'x', status: 409, errorCode: 'ECR-CALC-0409', messageKey: ScriptChangedMessageKey },
        };
      }

      return {};
    },
  });

  return { sent: held.sent, release: held.release, scriptGets: () => scriptGets, catalogueGets: () => catalogueGets };
}

function show(): ReturnType<typeof renderKeepMounted> {
  return renderKeepMounted(
    <Routes>
      <Route path="/admin/methodologies/:id/versions/:vid/script" element={<MethodologyScriptPage />} />
    </Routes>,
    '/admin/methodologies/1/versions/12/script',
  );
}

const editor = (): HTMLTextAreaElement => screen.getByLabelText('⟦methodologyScript.editorLabel⟧');

async function loaded(text = ServerText): Promise<HTMLTextAreaElement> {
  await waitFor(() => {
    expect(editor().value).toBe(text);
  });

  return editor();
}

afterEach(() => {
  vi.unstubAllGlobals();
  cursorAt = 0;
});

// ⚠ The page pulls lazy modules and several requests: under load (full suite, Windows) the typical one-second `waitFor`/`findBy`
// is too small — the test failed only in the full run, passed in isolation. The wait conditions are the same, only the timeout is longer.
configure({ asyncUtilTimeout: 10_000 });

describe('MethodologyScriptPage', { timeout: 30_000 }, () => {
  it('F400: the editor is given what the system has, read once however much is typed', async () => {
    const { catalogueGets } = server();
    show();
    const field = await loaded();
    await waitFor(() => {
      expect(offered()).toEqual(['MADE_TODAY']);
    });
    for (let typed = 1; typed <= 20; typed++) fireEvent.change(field, { target: { value: ServerText + 'x'.repeat(typed) } });
    await waitFor(() => {
      expect(editor().value).toHaveLength(ServerText.length + 20);
    });
    expect(offered()).toEqual(['MADE_TODAY']);
    expect(catalogueGets()).toBe(1);
  });

  it('«Перезавантажити» за ідентичних даних повертає серверний текст і не лишає прапорця перезапису', async () => {
    const api = server();
    const view = show();
    // An identical response in prod keeps the cache reference (structural sharing) — the effect on `script.data` then does not
    // fire. The test makes this deterministic, because object identity in jsdom is not guaranteed.
    view.client.setQueryDefaults(scriptKeys.script(12), {
      structuralSharing: (previous, next) =>
        JSON.stringify(previous) === JSON.stringify(next) ? previous : next,
    });
    const area = await loaded();

    // Edit → «Save» → server: hash did not match → conflict.
    fireEvent.change(area, { target: { value: 'var mine = 2;' } });
    fireEvent.click(await screen.findByText('⟦methodologies.save⟧'));
    await waitFor(() => {
      expect(api.sent).toHaveLength(1);
    });
    api.release();
    const reload = await screen.findByText('⟦methodologyScript.conflict.reload⟧', undefined, { timeout: 5000 });
    expect(screen.getByTestId('script-conflict')).toBeTruthy();

    const before = api.scriptGets();
    fireEvent.click(reload);
    // The response is identical to the cache (same `hash`/`text`) — the cache does not change, but the text must become the server's.
    await waitFor(() => {
      expect(api.scriptGets()).toBeGreaterThan(before);
      expect(editor().value).toBe(ServerText);
    });
    await waitFor(() => {
      expect(screen.queryByTestId('script-conflict')).toBeNull();
    });

    // Then the person types; a background cache refresh (another tab saved) must not overwrite what was typed.
    fireEvent.change(editor(), { target: { value: 'var typing = 3;' } });
    act(() => {
      view.client.setQueryData(scriptKeys.script(12), {
        diagnostics: [], engine: 'Script', hash: 'h2', isDraft: true, text: 'var other = 4;',
        outline: { tables: [], inputs: [], outputs: [], substances: [], imports: [], constants: [], functions: [], variables: [] },
      });
    });
    await act(async () => {
      await Promise.resolve();
    });
    expect(editor().value).toBe('var typing = 3;');
  });

  it('лише читання: опублікована версія — редактор не редагується, «Зберегти» й «Редагувати як таблицю» немає', async () => {
    server({ status: 'Published', isEditable: false, isDraft: false });
    show();
    const area = await loaded();

    expect(area.readOnly).toBe(true);
    expect(screen.queryByText('⟦methodologies.save⟧')).toBeNull();
    expect(screen.queryByText('⟦methodologyScript.editConstTable⟧')).toBeNull();
    expect(screen.getByText('⟦methodologies.readOnly⟧')).toBeTruthy();
    // Tabs on the right work for reading too.
    expect(screen.getByText('⟦methodologyScript.tab.preview⟧')).toBeTruthy();
  });

  /**
   * For previewing a Module-level version the server answers 422 `scriptPreviewModuleLevel`: the tab is disabled with an explanation,
   * open by default — «Inputs and outputs». For an ordinary version the tab is available and opened first.
   * Mutation: remove `disabled`/the switch effect to `io` in `MethodologyScriptPage` (or the condition `version?.level === 'Module'`) — red.
   */
  it('версія рівня Module: вкладка перегляду вимкнена з поясненням, відкрито «Входи й виходи»', async () => {
    server({ level: 'Module' });
    show();
    await loaded();

    const tab = await screen.findByTestId('script-preview-tab-disabled');
    expect(tab.hasAttribute('disabled') || tab.getAttribute('aria-disabled') === 'true' || tab.getAttribute('data-disabled') === 'true').toBe(true);
    expect(screen.getByTestId('script-preview-module-level').textContent).toContain('⟦methodologyScript.preview.moduleLevel⟧');
    await waitFor(() => {
      expect(screen.getByRole('tab', { name: '⟦methodologyScript.tab.io⟧' }).getAttribute('aria-selected')).toBe('true');
    });

    fireEvent.click(tab);
    expect(screen.getByRole('tab', { name: '⟦methodologyScript.tab.io⟧' }).getAttribute('aria-selected')).toBe('true');
  });

  it('версія рівня Configuration: вкладка перегляду доступна й відкрита першою, пояснення немає', async () => {
    server();
    show();
    await loaded();

    expect(screen.queryByTestId('script-preview-tab-disabled')).toBeNull();
    expect(screen.queryByTestId('script-preview-module-level')).toBeNull();
    expect(screen.getByRole('tab', { name: '⟦methodologyScript.tab.preview⟧' }).getAttribute('aria-selected')).toBe('true');
  });

  it('лише читання: чернетка, але користувач без права редагування формул', async () => {
    server({ permissions: ['Calculation.View'] });
    show();
    const area = await loaded();

    expect(area.readOnly).toBe(true);
    expect(screen.queryByText('⟦methodologies.save⟧')).toBeNull();
    expect(screen.queryByText('⟦methodologyScript.editConstTable⟧')).toBeNull();
  });

  it('чернетка з правом правки: редактор активний, «Зберегти» й «Редагувати як таблицю» є', async () => {
    server();
    show();
    const area = await loaded();

    expect(area.readOnly).toBe(false);
    expect(screen.getByText('⟦methodologies.save⟧')).toBeTruthy();
    expect(screen.getByText('⟦methodologyScript.editConstTable⟧')).toBeTruthy();
  });

  it('«Застосувати» в таблиці коефіцієнтів вставляє коментарі й `1.0` у скрипт без серверного format-const', async () => {
    const literal = ['{', '    // зима', '    A: { x: 1.0, y: 2 }, // холодно', '}'].join('\n');
    const text = `const EF = ${literal};`;
    const api = server({ text });
    show();
    await loaded(text);

    cursorAt = text.indexOf('x:');
    fireEvent.click(screen.getByText('⟦methodologyScript.editConstTable⟧'));
    // The grid opened; we change `y` — the `A` entry is printed in canon form, but comments stay, and `1.0` — verbatim.
    const cell = await waitFor(() => {
      const found = screen.getAllByRole('textbox').find((input) => (input as HTMLInputElement).value === '2');
      expect(found).toBeDefined();

      return found as HTMLElement;
    });
    fireEvent.change(cell, { target: { value: '5' } });
    fireEvent.click(screen.getByText('⟦methodologyScript.constTable.apply⟧'));

    await waitFor(() => {
      expect(editor().value).toBe(
        `const EF = ${['{', '    // зима', '    A: { x: 1.0, y: 5 }, // холодно', '}'].join('\n')};`,
      );
    });
    expect(api.sent.some((request) => request.includes('format-const'))).toBe(false);
  });
});
