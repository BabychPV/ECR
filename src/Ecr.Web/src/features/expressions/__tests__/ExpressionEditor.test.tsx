import { describe, it, expect, vi, afterEach } from 'vitest';
import { act, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ExpressionEditor } from '../ExpressionEditor';
import type { ExpressionValidationDto } from '@/api/types';
import { testTheme } from '@/test/render';

/**
 * Stale validation on fast typing (`Q-253`).
 *
 * ⛔ The "Validation on input" effect (`ExpressionEditor.tsx`, ~161-185) had no
 * protection at all against a response arriving AFTER a newer one: there was neither an
 * `AbortController`, nor a `disposed` flag, nor a comparison with the current `value`.
 * The two other async effects in the same file (editor creation,
 * language composition) already have a `disposed` flag — this one was the only exception, and
 * precisely the one that restarts most often (every pause in typing). Consequence: a
 * slower request for the OLD text that finishes LATER than the request for the
 * NEW one silently overwrote both the underlines in the editor and `onValidated`, which
 * `ExpressionsPage.tsx` renders directly as the list of findings.
 *
 * The test mocks `validateExpression` and deliberately resolves the FIRST call (for the
 * older text) AFTER the second (for the newer) — exactly the race that
 * broke the screen. The mutation proof (RED → GREEN) is in the file itself: without
 * `AbortController` (`Q-253`, comment below) this test fails, because the stale
 * result overwrites the fresh one.
 */

const validateExpressionMock = vi.fn();

vi.mock('@/features/expressions/api', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/features/expressions/api')>();
  return {
    ...actual,
    validateExpression: (...args: Parameters<typeof actual.validateExpression>) =>
      validateExpressionMock(...args) as ReturnType<typeof actual.validateExpression>,
    expressionMetadata: vi.fn().mockResolvedValue({ functions: [], constants: [] }),
  };
});

/** A minimal fake Monaco — without a real Monaco editor in jsdom (`D1-12`). */
vi.mock('@/features/expressions/monaco', () => {
  const model = { getValue: () => '', dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: () => 'ecr-methodology',
    applyGrammar: () => {},
    setTheme: () => {},
    showDiagnostics: vi.fn(),
    create: () => {
      let value = '';
      let changeHandler: (() => void) | null = null;

      return {
        getValue: () => value,
        setValue: (next: string) => {
          value = next;
          changeHandler?.();
        },
        getModel: () => model,
        onDidChangeModelContent: (handler: () => void) => {
          changeHandler = handler;
        },
        dispose: () => {},
      };
    },
  };
});

const { showDiagnostics } = await import('../monaco');

/** A controlled promise — the test itself decides when and in what order to resolve. */
function deferred<T>(): { promise: Promise<T>; resolve: (value: T) => void } {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
}

function resultFor(marker: string): ExpressionValidationDto {
  return {
    diagnostics: [],
    resultType: marker,
    skippedChecks: [],
  } as unknown as ExpressionValidationDto;
}

afterEach(() => {
  vi.mocked(validateExpressionMock).mockReset();
  vi.mocked(showDiagnostics).mockClear();
});

describe('ExpressionEditor: перевірка при введенні не показує застарілий результат', () => {
  it('запит для СТАРОГО тексту, що завершується ПІЗНІШЕ за новий — не переписує результат', async () => {
    const first = deferred<ExpressionValidationDto>();
    const second = deferred<ExpressionValidationDto>();

    validateExpressionMock.mockImplementationOnce(() => first.promise);
    validateExpressionMock.mockImplementationOnce(() => second.promise);

    const onValidated = vi.fn();

    const { rerender } = render(
      <MantineProvider theme={testTheme}>
        <ExpressionEditor
          value="A"
          onChange={() => {}}
          dialect="Methodology"
          ariaLabel="вираз"
          onValidated={onValidated}
        />
      </MantineProvider>,
    );

    // We let the editor mount (`await import('./monaco')`, mocked) and
    // the validation effect fire for the initial value "A".
    await act(async () => {
      await new Promise((r) => setTimeout(r, 450));
    });

    await waitFor(() => expect(validateExpressionMock).toHaveBeenCalledTimes(1));
    // ⚠ We check only the first three arguments: `signal` (the fourth) is exactly what
    // is missing on the unfixed code (`Q-253`), so a strict check of its
    // presence would make this test red for the WRONG reason, earlier
    // than it reaches the main assertion below.
    expect(validateExpressionMock.mock.calls[0]?.slice(0, 3)).toEqual(['A', 'Methodology', {}]);

    // The user appends text — exactly as before, just faster than
    // `ValidateDelay` (so the previous request would NOT have gone out yet in real
    // typing; here it has gone out, and that is why this scenario is the worst:
    // the request for "A" is already in flight when the text became "AB").
    rerender(
      <MantineProvider theme={testTheme}>
        <ExpressionEditor
          value="AB"
          onChange={() => {}}
          dialect="Methodology"
          ariaLabel="вираз"
          onValidated={onValidated}
        />
      </MantineProvider>,
    );

    await act(async () => {
      await new Promise((r) => setTimeout(r, 450));
    });

    await waitFor(() => expect(validateExpressionMock).toHaveBeenCalledTimes(2));
    expect(validateExpressionMock.mock.calls[1]?.slice(0, 3)).toEqual(['AB', 'Methodology', {}]);

    // The race: the NEW request ("AB") finishes FIRST, the old one ("A") second.
    await act(async () => {
      second.resolve(resultFor('AB'));
      await Promise.resolve();
    });

    await act(async () => {
      first.resolve(resultFor('A'));
      await Promise.resolve();
      await Promise.resolve();
    });

    // ⛔ The main assertion: the last `onValidated` call must correspond to the
    // LAST entered text ("AB"), not to what arrived last
    // physically ("A"). Before the fix (`Q-253`) the stale result overwrote the
    // fresh one UNCONDITIONALLY — this test fails on the unfixed code.
    const lastCall = onValidated.mock.calls.at(-1)?.[0] as ExpressionValidationDto | undefined;
    expect(lastCall?.resultType).toBe('AB');
    expect(lastCall?.resultType).not.toBe('A');
  });
});
