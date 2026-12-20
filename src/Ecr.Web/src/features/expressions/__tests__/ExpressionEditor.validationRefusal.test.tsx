import type { JSX } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ExpressionEditor } from '../ExpressionEditor';
import { EcrApiError } from '@/api/client';
import { testTheme } from '@/test/render';

/**
 * Directive No. 15 §0, rule `L10`: **refusal ≠ empty** — now for the editor's
 * second request.
 *
 * ⛔ The defect scenario. The "Validation on input" effect (`ExpressionEditor.tsx`)
 * caught the `validateExpression` error and did `throw error` with it — inside
 * `void (async () => { … })()`. What is thrown from there reaches NO React
 * error boundary: the async IIFE hands its promise to nobody, so this is an unhandled
 * rejection (`unhandledrejection` in the browser; in tests — "noise" that fails
 * nothing). On screen — exactly nothing.
 *
 * ⚠ And this "nothing" is worse than an empty screen: `POST /expressions/validate` is the
 * ONLY source of underlines. No response → `showDiagnostics` was not
 * called → the field looks exactly as it does for a flawless formula. The author
 * reads a clean field as "no errors", although in fact nobody checked
 * anything, and learns the truth only when saving the version.
 *
 * ⚠ The mirror (case B) is mandatory: this could be "fixed" with a banner on
 * any promise rejection — but cancellation (`AbortError`) is not an exceptional
 * event here, it is the NORM of fast typing (each text change cancels the previous
 * request). Such a "fix" would give a banner on every keystroke, and case B
 * fails it.
 */

/**
 * Server refusal on `POST /api/v1/expressions/validate`.
 *
 * ⚠ `messageKey` is mandatory: without it `problemText` hides `detail`
 * (`shared/ui/problemText.ts`). We anchor on the CODE regardless — it
 * is always shown and does not depend on the assembled string catalogue.
 */
const RefusalCode = 'ECR-SYS-0500';

function validationRefusal(): EcrApiError {
  return new EcrApiError({
    type: 'about:blank',
    title: 'Internal Server Error',
    status: 500,
    detail: 'перевірити вираз не вдалося',
    errorCode: RefusalCode,
    correlationId: 'cid-expr-validate-1',
    extensions2: { messageKey: 'err.ECR-SYS-0500.contactAdmin' },
  });
}

/**
 * Request cancellation — what `fetch` throws on `AbortController.abort()`.
 *
 * ⛔ The refusal code here is a DELIBERATE decoy, not realism. The product itself distinguishes
 * cancellation from refusal ONLY by `error.name === 'AbortError'`
 * (`isAbortError`), so for the predicate this error is indistinguishable from a real
 * `DOMException`. The code lets the mirror anchor to the banner precisely: the `alert`
 * `role` in Mantine is carried by more than the needed banner, and searching by role would mean
 * an assertion that does not distinguish one banner from another.
 *
 * ⚠ The code must come from the CATALOGUE (`ErrorCodes.cs`), even though it is a decoy here:
 * the guard `ClientErrorCodeTests.Клієнт_не_згадує_кодів_яких_немає_в_каталозі`
 * reads ALL of `src/Ecr.Web/src`, not distinguishing product from test. The invented
 * `ECR-SYS-0499` turned the `test` and `server` gates red on the shared branch. We take
 * `ECR-SYS-0503` — a valid code, precisely because it is NOT the one in `refusal()`:
 * the mirror still distinguishes cancellation from refusal.
 */
const AbortDecoyCode = 'ECR-SYS-0503';

function abortRefusal(): EcrApiError {
  const error = new EcrApiError({
    type: 'about:blank',
    title: 'Aborted',
    status: 499,
    detail: 'запит скасовано',
    errorCode: AbortDecoyCode,
    correlationId: 'cid-expr-validate-abort',
    extensions2: { messageKey: 'err.ECR-SYS-0503.contactAdmin' },
  });

  error.name = 'AbortError';
  return error;
}

const validateMock = vi.fn();

vi.mock('@/features/expressions/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/expressions/api')>();
  return {
    ...actual,
    expressionMetadata: vi.fn().mockResolvedValue({
      functions: [],
      constants: [],
      formulas: [],
      arguments: [],
      headers: [],
      sources: [],
    }),
    validateExpression: (...args: Parameters<typeof actual.validateExpression>) =>
      validateMock(...args) as ReturnType<typeof actual.validateExpression>,
  };
});

/** Minimal fake Monaco — the same shape as in the neighbouring files (`D1-12`). */
vi.mock('@/features/expressions/monaco', () => {
  const model = { getValue: () => '', dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: () => 'ecr-methodology',
    applyGrammar: () => {},
    setTheme: () => {},
    showDiagnostics: vi.fn(),
    /*
     * ⚠ The fake PLANTS a real `<textarea>` into the node with the same accessible name
     * as Monaco. Without this the assertion "the editor stayed on screen" would be
     * green even when the host node is not mounted at all, and the
     * mutation "hide the editor behind the banner" would not turn red.
     */
    create: (host: HTMLElement, options: { value: string; ariaLabel: string }) => {
      let value = options.value;

      const area = host.ownerDocument.createElement('textarea');
      area.setAttribute('aria-label', options.ariaLabel);
      area.value = options.value;
      host.appendChild(area);

      return {
        getValue: () => value,
        setValue: (next: string) => {
          value = next;
          area.value = next;
        },
        getModel: () => model,
        onDidChangeModelContent: () => {},
        dispose: () => {
          area.remove();
        },
      };
    },
  };
});

function editorFor(value: string): JSX.Element {
  return (
    <MantineProvider theme={testTheme}>
      <ExpressionEditor
        value={value}
        onChange={() => {}}
        dialect="Methodology"
        ariaLabel="вираз"
      />
    </MantineProvider>
  );
}

/** A pause longer than `ValidateDelay` (400 ms) — so the deferred validation fires. */
async function pastValidateDelay(): Promise<void> {
  await act(async () => {
    await new Promise((r) => setTimeout(r, 450));
  });
}

beforeEach(() => {
  validateMock.mockReset();
});

describe('ExpressionEditor: відмова перевірки ≠ «помилок немає» (L10)', () => {
  it('А: перевірка відмовила — на екрані причина з кодом, редактор лишається робочим', async () => {
    validateMock.mockRejectedValue(validationRefusal());

    render(editorFor('SUM(1)'));
    await pastValidateDelay();

    /*
     * ⛔ The banner is the FIRST assertion. If the editor were checked first, the test would be
     * green even on unfixed code: the field is in place there too — silently and
     * without underlines.
     *
     * ⚠ Search by CODE, not by `role="alert"`: other banners carry this role too.
     */
    // ⚠ A 2 s ceiling, not the default: on working code the banner appears within
    // microtasks after the response, and a long ceiling would only slow the RED
    // run — moreover, exceeding the default 5 s of the test, it would turn
    // the clear "no element with such text" into an opaque "Test timed out".
    const code = await screen.findByText(RefusalCode, undefined, { timeout: 2000 });
    expect(code).not.toBeNull();
    expect(screen.getByText('cid-expr-validate-1')).not.toBeNull();

    // ⛔ Writing an expression without validation is legitimate: the banner sits NEXT TO the field, not
    // instead of it. Hiding or blocking the editor because validation is
    // unavailable would take away work instead of naming the reason.
    expect(screen.getByLabelText('вираз')).not.toBeNull();
  });

  it('Б: запит скасовано (звичайний стан швидкого набору) — банера НЕМАЄ', async () => {
    /*
     * The mock behaves like a real `fetch` with a signal: it does not complete on its own, but
     * rejects exactly when the editor cancels the request from its cleanup.
     */
    validateMock.mockImplementation(
      (_expression: string, _dialect: string, _placement: unknown, signal: AbortSignal) =>
        new Promise((_resolve, reject) => {
          signal.addEventListener('abort', () => {
            reject(abortRefusal());
          });
        }),
    );

    const { rerender } = render(editorFor('A'));
    await pastValidateDelay();
    await waitFor(() => expect(validateMock).toHaveBeenCalledTimes(1), { timeout: 2000 });

    // The user keeps typing — the previous request is cancelled by the effect cleanup.
    rerender(editorFor('AB'));

    await act(async () => {
      await Promise.resolve();
      await Promise.resolve();
      await new Promise((r) => setTimeout(r, 50));
    });

    /*
     * ⛔ The mirror: a banner on every keystroke is not a fix but a second
     * lie in place of the first. Cancellation is the norm, not a refusal.
     */
    expect(screen.queryByText(AbortDecoyCode)).toBeNull();
    expect(screen.getByLabelText('вираз')).not.toBeNull();
  });

  it('В: «повторити» після відмови знімає банер', async () => {
    validateMock.mockRejectedValueOnce(validationRefusal());
    validateMock.mockResolvedValue({ diagnostics: [], resultType: 'Number', skippedChecks: [] });

    render(editorFor('SUM(1)'));
    await pastValidateDelay();
    await screen.findByText(RefusalCode, undefined, { timeout: 2000 });

    // ⛔ There are no dead-end screens (`FR-14.24`): "retry" must restart
    // EXACTLY this request, not be a caption on the banner.
    await act(async () => {
      fireEvent.click(screen.getByRole('button'));
    });

    await pastValidateDelay();
    await waitFor(() => expect(screen.queryByText(RefusalCode)).toBeNull(), { timeout: 2000 });
  });
});
