import { useEffect, useState, type JSX } from 'react';
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ExpressionEditor } from '../ExpressionEditor';

/**
 * Audit 2026-09-16, §10.3: a race between the asynchronous loading of Monaco and
 * the arrival of the formula text from the server.
 *
 * ⛔ The editor-creation effect has an EMPTY dependency list (and must be
 * so — recreating would reset the cursor on every letter), so `value`
 * read in its body is the `value` AT MOUNT TIME. The effect
 * that syncs an external change (`[value]`) with `editor.current === null`
 * (Monaco not loaded yet) quietly does nothing and is not
 * rerun: `ready` was not among its dependencies.
 *
 * **Scenario:** the form opens the editor with `value=""` while it asynchronously
 * loads the formula text. The Monaco chunk weighs ~818 KB gzip — over a
 * corporate channel it easily arrives LATER than a short formula request.
 * Then `value` manages to change from `""` to the real text BEFORE Monaco
 * has loaded, the editor is created with the stale `""`, and the user sees
 * an empty field under a filled formula. The very first keypress quietly
 * overwrites the parent's correct state with the nearly empty editor content.
 *
 * ⚠ The key of the test is that the FACTORY of the `../monaco` mock is delayed by a promise that
 * the test itself opens. That is "the chunk takes longer than the request": `await import('./monaco')`
 * inside the effect stays unresolved exactly until the test says
 * otherwise — just as a slow channel would hold it.
 *
 * ⛔ The "channel" and the fake editor's state are ONE PER TEST, and that is a condition
 * of the proof, not tidiness. Both tests write to `state.value` (the second
 * appends a space there) and both open the channel; one shared promise for
 * the whole file would mean the proof stays a proof only in the order in
 * which the tests are written. In the reverse order the first test saw in
 * `state.value` the tail of the second (`AssertionError: expected 'SUM(C1:C12) * 1000 '
 * to be ''`), and the channel was already open BEFORE mounting — i.e. the race the test
 * calls its subject did not happen at all. `vi.resetModules()` here is
 * mandatory together with the reset: without it `../monaco` stays in the registry
 * from the first test, the factory no longer runs, and nobody waits for the
 * new "channel".
 */
const hoisted = vi.hoisted(() => {
  const state = { value: '', changeHandler: null as (() => void) | null };

  let open = (): void => {};
  let chunk = Promise.resolve();

  const reset = (): void => {
    state.value = '';
    state.changeHandler = null;
    chunk = new Promise<void>((resolve) => {
      open = resolve;
    });
  };

  reset();

  return { chunk: () => chunk, openChunk: () => open(), state, reset };
});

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

vi.mock('@/features/expressions/monaco', async () => {
  // ⛔ The race lives right here: until the test opens the "channel", the editor's
  // dynamic import does not complete.
  await hoisted.chunk();

  const model = { getValue: () => hoisted.state.value, dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: () => 'ecr-methodology',
    applyGrammar: () => {},
    setTheme: () => {},
    showDiagnostics: vi.fn(),
    create: (_host: HTMLElement, options: { value?: string }) => {
      hoisted.state.value = options.value ?? '';

      return {
        getValue: () => hoisted.state.value,
        setValue: (next: string) => {
          hoisted.state.value = next;
        },
        getModel: () => model,
        onDidChangeModelContent: (handler: () => void) => {
          hoisted.state.changeHandler = handler;
        },
        dispose: () => {},
      };
    },
  };
});

/** Formula text that "the server returns" already after the editor is mounted. */
const Formula = 'SUM(C1:C12) * 1000';

/**
 * The same pattern as the real formula form: the editor mounts with
 * an empty value, and the text arrives from the server in a separate request.
 */
function FormulaDialog(): JSX.Element {
  const [expression, setExpression] = useState('');

  useEffect(() => {
    // A short formula request — completes EARLIER than the Monaco chunk.
    setExpression(Formula);
  }, []);

  return (
    <>
      <ExpressionEditor
        value={expression}
        onChange={setExpression}
        dialect="Methodology"
        ariaLabel="вираз"
      />
      <output aria-label="parent-value">{expression}</output>
    </>
  );
}

describe('ExpressionEditor: текст, що прийшов до завантаження Monaco, не губиться (§10.3)', () => {
  beforeEach(() => {
    // Registry first, then state: `resetModules` only drops `../monaco` from
    // the cache, and the new test will wait on the promise that `reset` creates.
    vi.resetModules();
    hoisted.reset();
  });

  it('редактор показує формулу, а не порожнечу, з якою його змонтували', async () => {
    render(
      <MantineProvider>
        <FormulaDialog />
      </MantineProvider>,
    );

    // The formula is already in the parent's state — the editor does NOT exist yet.
    expect(screen.getByLabelText('parent-value').textContent).toBe(Formula);
    expect(hoisted.state.value).toBe('');

    // And only now does the Monaco chunk arrive.
    await act(async () => {
      hoisted.openChunk();
      await Promise.resolve();
      await Promise.resolve();
    });

    // ⛔ Mutation proof (RED before the fix): the editor was created with `value`
    // captured at mount, i.e. with `''`, while the `[value]` effect had already
    // run on a `null` editor and did not repeat — the field stayed
    // empty forever.
    expect(hoisted.state.value).toBe(Formula);
  });

  it('перше натискання клавіші не стирає формулу батька', async () => {
    render(
      <MantineProvider>
        <FormulaDialog />
      </MantineProvider>,
    );

    await act(async () => {
      hoisted.openChunk();
      await Promise.resolve();
      await Promise.resolve();
    });

    // The user appends a character to the editor — the same path by which Monaco
    // reports a content change.
    await act(async () => {
      hoisted.state.value = `${hoisted.state.value} `;
      hoisted.state.changeHandler?.();
      await Promise.resolve();
    });

    // ⛔ Before the fix the editor held `''`, so the very first keypress handed the parent
    // an almost empty string — and the correct formula vanished without a trace.
    expect(screen.getByLabelText('parent-value').textContent).toBe(`${Formula} `);
  });
});
