import { useState, type JSX } from 'react';
import { describe, it, expect, vi } from 'vitest';
import { act, render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider, TextInput } from '@mantine/core';
import { ExpressionEditor } from '../ExpressionEditor';
import { testTheme } from '@/test/render';

/**
 * UI audit, lane 5: «Formula dialog silently wipes the "Code" field the
 * moment you edit the expression» (`docs/build/audit-drafts/lane5-formula-
 * code-field-cleared-on-expression-edit.md`).
 *
 * ⛔ The root — the editor creation effect (`ExpressionEditor.tsx`, a useEffect with an
 * empty dependency list) registers `onDidChangeModelContent`
 * ONCE. The closure of that listener captured `onChange` ITSELF, passed as a
 * prop — and form calls typically pass an inline arrow
 * (`(value) => setEditing({ ...editing, expression: value })`), which reads
 * FROM ITS OWN CLOSURE the current `editing` AT THE MOMENT the editor was mounted
 * (an empty draft code). Every next character typed in the expression
 * called THIS stale arrow — and it overwrote the current state
 * (with the already entered code) with the stale one (without the code), erasing the code silently.
 *
 * ⚠ Monaco is mocked — jsdom does not render its canvas/contentEditable
 * (`D1-12`, the same technique as `ExpressionEditor.test.tsx`). The test
 * hook `__typeIntoEditor`, added to the mocked module, calls EXACTLY THE SAME
 * `onDidChangeModelContent` listener that the component registers — i.e. the same
 * code branch as a real key press in Monaco.
 */
vi.mock('@/features/expressions/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/expressions/api')>();
  return {
    ...actual,
    validateExpression: vi
      .fn()
      .mockResolvedValue({ diagnostics: [], resultType: 'Number', skippedChecks: [] }),
    expressionMetadata: vi.fn().mockResolvedValue({ functions: [], constants: [] }),
  };
});

vi.mock('@/features/expressions/monaco', () => {
  let internalValue = '';
  let changeHandler: (() => void) | null = null;
  const model = { getValue: () => internalValue, dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: () => 'ecr-methodology',
    applyGrammar: () => {},
    setTheme: () => {},
    showDiagnostics: vi.fn(),
    create: () => ({
      getValue: () => internalValue,
      setValue: (next: string) => {
        internalValue = next;
      },
      getModel: () => model,
      onDidChangeModelContent: (handler: () => void) => {
        changeHandler = handler;
      },
      dispose: () => {},
    }),
    // Test hook: imitates a physical key press in the editor.
    __typeIntoEditor: (text: string) => {
      internalValue = text;
      changeHandler?.();
    },
  };
});

interface Draft {
  code: string;
  expression: string;
}

/**
 * The same pattern as the methodology formula dialog
 * (`MethodologyVersionsPage.tsx`): a "Code" field above `ExpressionEditor`,
 * both are parts of one `editing` state object, and the `onChange` of each
 * field is an inline arrow that spreads the current `editing`.
 */
function FormulaDialog(): JSX.Element {
  const [editing, setEditing] = useState<Draft>({ code: '', expression: '' });

  return (
    <>
      <TextInput
        aria-label="Code"
        value={editing.code}
        onChange={(event) => setEditing({ ...editing, code: event.currentTarget.value })}
      />
      <ExpressionEditor
        value={editing.expression}
        onChange={(value) => setEditing({ ...editing, expression: value })}
        dialect="Methodology"
        ariaLabel="вираз"
      />
      <output aria-label="code-echo">{editing.code}</output>
    </>
  );
}

describe('ExpressionEditor: правка виразу не стирає інші поля форми (lane5)', () => {
  it('редагування виразу ПІСЛЯ введення коду лишає код на місці', async () => {
    render(
      <MantineProvider theme={testTheme}>
        <FormulaDialog />
      </MantineProvider>,
    );

    // Let the editor mount (the mocked `await import('./monaco')`).
    await act(async () => {
      await Promise.resolve();
    });

    fireEvent.change(screen.getByLabelText('Code'), { target: { value: 'LANE5_F2' } });
    expect(screen.getByLabelText('code-echo').textContent).toBe('LANE5_F2');

    // The user clicks into the expression editor and presses one character.
    const monaco = (await import('../monaco')) as unknown as {
      __typeIntoEditor: (text: string) => void;
    };
    await act(async () => {
      monaco.__typeIntoEditor(')');
    });

    // ⛔ Mutation proof (RED on the unfixed code): without `onChangeRef`
    // '' would come back here — a stale closure captured at the mounting
    // of the editor (when `editing.code` was still empty) would have overwritten the code.
    expect(screen.getByLabelText('code-echo').textContent).toBe('LANE5_F2');
  });
});
