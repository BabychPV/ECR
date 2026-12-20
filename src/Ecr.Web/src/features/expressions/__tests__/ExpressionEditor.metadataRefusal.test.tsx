import type { JSX } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ExpressionEditor } from '../ExpressionEditor';
import { completionAt, completionsFor } from '../completion';
import { EcrApiError } from '@/api/client';
import type { ExpressionMetadataDto } from '@/api/types';
import { testTheme } from '@/test/render';

/**
 * Directive №15 §0, rule `L10`: **failure ≠ empty**.
 *
 * ⛔ Defect scenario. The "Language composition" effect (`ExpressionEditor.tsx`, ~183-206 before
 * the fix) read `expressionMetadata(dialect, placement)` via `await` WITHOUT a
 * `catch`. A failure had three consequences at once, and none of them is visible:
 *
 * 1. an unhandled promise rejection (`unhandledrejection` in the browser);
 * 2. `metadata.current` stayed `undefined`, and `completionsFor` on `undefined`
 *    returns an EMPTY list — i.e. autocompletion looked exactly
 *    like in a dialect that truly has no functions;
 * 3. `applyGrammar` was not called, so unknown names were not highlighted —
 *    even a typo in a function name stayed without any sign.
 *
 * ⚠ This is not "the reference was not shown" but "it was reported that the reference is empty": the
 * formula author presses Ctrl+Space, sees nothing, concludes "there are no hints
 * here" and goes on writing names from memory — blind, while the server will reject
 * the version at the very first unknown name.
 *
 * ⚠ The mirror (case B) is mandatory: this could be "fixed" with a banner
 * hanging there ALWAYS, and case B breaks such a fix.
 */

/**
 * Server refusal on `GET /api/v1/expressions/metadata`.
 *
 * ⚠ `messageKey` is mandatory: without it `problemText` hides `detail`
 * (`shared/ui/problemText.ts` — a detail without a catalog key is written in a foreign
 * language), and an assertion about the refusal text would be green on any code.
 * We still anchor to the CODE: it is always shown and does not depend on
 * whether the string catalog is assembled in the test environment.
 */
const RefusalCode = 'ECR-SYS-0500';

function metadataRefusal(): EcrApiError {
  return new EcrApiError({
    type: 'about:blank',
    title: 'Internal Server Error',
    status: 500,
    detail: 'склад мови зібрати не вдалося',
    errorCode: RefusalCode,
    correlationId: 'cid-expr-metadata-1',
    extensions2: { messageKey: 'err.ECR-SYS-0500.contactAdmin' },
  });
}

/** A language composition with one function — exactly as many as the mirror needs. */
function metadataWithRound(): ExpressionMetadataDto {
  return {
    functions: [
      {
        name: 'Round',
        minArgs: 1,
        maxArgs: 2,
        resultType: 'Number',
        acceptsRange: false,
        tier: 'Core',
      },
    ],
    constants: [],
    formulas: [],
    arguments: [],
    headers: [],
    sources: [],
  };
}

const metadataMock = vi.fn();

vi.mock('@/features/expressions/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/expressions/api')>();
  return {
    ...actual,
    validateExpression: vi
      .fn()
      .mockResolvedValue({ diagnostics: [], resultType: 'Number', skippedChecks: [] }),
    expressionMetadata: (...args: Parameters<typeof actual.expressionMetadata>) =>
      metadataMock(...args) as ReturnType<typeof actual.expressionMetadata>,
  };
});

/**
 * A minimal fake Monaco — the same shape as in `ExpressionEditor.test.tsx`
 * and `ExpressionEditor.staleOnChange.test.tsx` (`D1-12`: the real Monaco in
 * jsdom renders for minutes).
 *
 * ⚠ The `__source` hook returns the same source function that the component passes to
 * `prepare`/`applyGrammar` — i.e. EXACTLY the closure from which the real
 * autocompletion provider takes the list (`monaco.ts`,
 * `registerCompletion`). Through it the hint list is checked by the same
 * path as in the browser, without Monaco itself.
 */
vi.mock('@/features/expressions/monaco', () => {
  let internalValue = '';
  let changeHandler: (() => void) | null = null;
  let source: (() => ExpressionMetadataDto | undefined) | null = null;
  const model = { getValue: () => internalValue, dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: (_dialect: string, metadataSource: () => ExpressionMetadataDto | undefined) => {
      source = metadataSource;
      return 'ecr-methodology';
    },
    applyGrammar: vi.fn(
      (
        _languageId: string,
        _dialect: string,
        metadataSource: () => ExpressionMetadataDto | undefined,
      ) => {
        source = metadataSource;
      },
    ),
    setTheme: () => {},
    showDiagnostics: vi.fn(),
    /*
     * ⚠ The fake PLANTS a real `<textarea>` into the node with the same accessible name
     * as Monaco (`monaco.ts`, `create`: `ariaLabel`). Without this the field
     * would exist only as a mock closure, and the assertion "the editor stayed
     * on screen" would be green even when the host node is not mounted
     * AT ALL: the mutation "hide the editor behind the banner" did not go red (verified).
     */
    create: (host: HTMLElement, options: { value: string; ariaLabel: string }) => {
      internalValue = options.value;

      const area = host.ownerDocument.createElement('textarea');
      area.setAttribute('aria-label', options.ariaLabel);
      area.value = options.value;
      host.appendChild(area);

      return {
        getValue: () => internalValue,
        setValue: (next: string) => {
          internalValue = next;
          area.value = next;
        },
        getModel: () => model,
        onDidChangeModelContent: (handler: () => void) => {
          changeHandler = handler;
        },
        dispose: () => area.remove(),
      };
    },
    /** Simulates a physical key press in the editor. */
    __typeIntoEditor: (text: string) => {
      internalValue = text;
      changeHandler?.();
    },
    /** The language composition source used by the hint providers. */
    __source: () => source?.(),
    __reset: () => {
      internalValue = '';
      changeHandler = null;
      source = null;
    },
  };
});

const monacoMock = (await import('../monaco')) as unknown as {
  applyGrammar: ReturnType<typeof vi.fn>;
  __typeIntoEditor: (text: string) => void;
  __source: () => ExpressionMetadataDto | undefined;
  __reset: () => void;
};

/**
 * The list of function hints — by the same path as in the browser:
 * `completionAt` parses the cursor position, `completionsFor` filters the language
 * composition taken from the closure registered by the component.
 */
function functionHints(typed: string): readonly string[] {
  const context = completionAt(typed, typed.length);
  if (context === null) return [];

  return completionsFor(context, monacoMock.__source()).map((item) => item.label);
}

function editorFor(onChange: (value: string) => void): JSX.Element {
  return (
    <MantineProvider theme={testTheme}>
      <ExpressionEditor value="" onChange={onChange} dialect="Methodology" ariaLabel="вираз" />
    </MantineProvider>
  );
}

/** Lets the mocked `await import('./monaco')` and the language composition effect mount. */
async function settle(): Promise<void> {
  await act(async () => {
    await Promise.resolve();
    await Promise.resolve();
  });
}

beforeEach(() => {
  metadataMock.mockReset();
  monacoMock.applyGrammar.mockClear();
  monacoMock.__reset();
});

describe('ExpressionEditor: відмова складу мови ≠ «функцій немає» (L10)', () => {
  it('А: запит складу мови відмовив — на екрані причина з кодом, редактор працює', async () => {
    metadataMock.mockRejectedValue(metadataRefusal());

    const onChange = vi.fn();
    render(editorFor(onChange));
    await settle();

    /*
     * ⛔ The banner is the FIRST assertion, and it is the `await`. If the editor were
     * checked first, the test would be green on unfixed code: the editor there
     * works too — silently and without hints.
     *
     * ⚠ Search by CODE, not by `role="alert"`: Mantine `Alert` sets this
     * role in other banners too, so the role does not distinguish the right one.
     */
    // ⚠ A 2 s ceiling, not the default: on working code the banner appears within
    // microtasks, and a long ceiling would only slow down the RED run.
    const code = await screen.findByText(RefusalCode, undefined, { timeout: 2000 });
    expect(code).not.toBeNull();
    expect(screen.getByText('cid-expr-metadata-1')).not.toBeNull();

    // ⛔ The editor stays operational: writing an expression without hints is legitimate —
    // the server validates anyway. Hiding the field because the reference is unavailable
    // would mean taking away the very ability to work.
    //
    // ⚠ First the field MUST BE in the document, and only then — that it accepts
    // input: the `onDidChangeModelContent` listener lives in a closure and
    // fires even when the node has already been removed from the DOM.
    expect(screen.getByLabelText('вираз')).not.toBeNull();

    await act(async () => {
      monacoMock.__typeIntoEditor('Round(1)');
    });

    expect(onChange).toHaveBeenCalledWith('Round(1)');

    // The reference really is empty — but now it says WHY, and that is the whole difference.
    expect(functionHints('Ro')).toEqual([]);
  });

  it('Б: склад мови приїхав — банера немає, підказки є', async () => {
    metadataMock.mockResolvedValue(metadataWithRound());

    render(editorFor(vi.fn()));
    await settle();

    await waitFor(() => expect(monacoMock.applyGrammar).toHaveBeenCalled(), { timeout: 2000 });

    // ⛔ The mirror: a banner that hangs always is not a fix but a second lie.
    expect(screen.queryByText(RefusalCode)).toBeNull();

    // Hints come from the same closure as in the real provider.
    expect(functionHints('Ro')).toEqual(['Round']);
  });

  it('В: «повторити» після відмови знімає банер і повертає підказки', async () => {
    metadataMock.mockRejectedValueOnce(metadataRefusal());
    metadataMock.mockResolvedValue(metadataWithRound());

    render(editorFor(vi.fn()));
    await settle();

    await screen.findByText(RefusalCode, undefined, { timeout: 2000 });

    // ⛔ There are no dead-end screens (`ФВ-14.24`): the "retry" action must
    // restart EXACTLY this request, not be a label on the banner.
    await act(async () => {
      fireEvent.click(screen.getByRole('button'));
    });

    await waitFor(() => expect(screen.queryByText(RefusalCode)).toBeNull(), { timeout: 2000 });
    expect(functionHints('Ro')).toEqual(['Round']);
  });
});
