import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { buildRequest, conflictTimeLabel, useCellPatch } from '../useCellPatch';
import { formatTime } from '@/shared/format';
import type { CellConflictDto } from '@/api/types';

/**
 * `BE-06`: the conflict reaches the UI with whose value, the author's name, and
 * the edit time - and with an honest `null` where the server knows nothing.
 *
 * ⛔ Before this work the hook returned `unknown[]`, and the server - stubs (`null`,
 * `""`, current server time). So there was nothing to show and nothing to show it with: the grid had
 * only the counter "cells changed: N", which leads to no action.
 */

const conflict: CellConflictDto = {
  rowKey: 'R1',
  columnCode: 'C2',
  yourValue: 9,
  theirValue: 12.4,
  theirUser: 'A. Serikbayev',
  theirOrigin: 'UserEdit',
  theirChangedAt: '2026-02-01T09:15:00.0000000Z',
  currentVersion: '0xFF',
};

function respondWithConflict(body: unknown): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify(body), {
          status: 409,
          headers: { 'Content-Type': 'application/problem+json' },
        }),
      ),
    ),
  );
}

function wrapper({ children }: { children: ReactNode }) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('useCellPatch — подробиці конфлікту', () => {
  it('чиє значення, ім’я автора й момент правки доїжджають у стан хука', async () => {
    respondWithConflict({
      title: 'Конфлікт',
      status: 409,
      errorCode: 'ECR-CELL-0409',
      correlationId: 'c1',
      conflicts: [conflict],
      moreConflicts: '0',
    });

    const { result } = renderHook(() => useCellPatch(7), { wrapper });

    await act(async () => {
      await expect(result.current.patch(buildRequest(700, 202602, []))).rejects.toThrow();
    });

    const [shown] = result.current.conflicts;

    expect(shown?.theirValue).toBe(12.4);

    // ⛔ NAME, not login and not SID (`R-A2`, `D-86`).
    expect(shown?.theirUser).toBe('A. Serikbayev');
    expect(shown?.theirChangedAt).toBe('2026-02-01T09:15:00.0000000Z');
    expect(result.current.moreConflicts).toBe(0);
  });

  it('обрізаний перелік несе лічильник решти — числом, хоч приходить рядком', async () => {
    respondWithConflict({
      title: 'Конфлікт',
      status: 409,
      errorCode: 'ECR-CELL-0409',
      correlationId: 'c1',
      conflicts: [conflict],

      // ⚠ The server puts numbers into the extension as STRINGS - that is the
      // `ProblemDetails` convention there (only `string` is substituted into the catalog template).
      moreConflicts: '37',
    });

    const { result } = renderHook(() => useCellPatch(7), { wrapper });

    await act(async () => {
      await expect(result.current.patch(buildRequest(700, 202602, []))).rejects.toThrow();
    });

    expect(result.current.moreConflicts).toBe(37);
  });

  it('сервер без лічильника (або з дурницею замість числа) дає 0, а не NaN', async () => {
    respondWithConflict({
      title: 'Конфлікт',
      status: 409,
      errorCode: 'ECR-CELL-0409',
      correlationId: 'c1',
      conflicts: [conflict],
      moreConflicts: 'багато',
    });

    const { result } = renderHook(() => useCellPatch(7), { wrapper });

    await act(async () => {
      await expect(result.current.patch(buildRequest(700, 202602, []))).rejects.toThrow();
    });

    // ⛔ `NaN` in the sentence "and N more cells" is worse than silence.
    expect(result.current.moreConflicts).toBe(0);
    expect(Number.isNaN(result.current.moreConflicts)).toBe(false);
  });
});

describe('conflictTimeLabel', () => {
  it('момент правки пишеться тим самим часом, що й решта екрана', () => {
    const at = new Date('2026-02-01T09:15:00Z');

    /*
     * ✎ 2026-09-19. The expected value was composed IN THE TEST the same way
     * the product composed it (`HH:MM` by hand). Such a test mirrors the
     * implementation and therefore cannot see that it diverges from the rest of the
     * app: under `en` every other timestamp is `2:05 PM`
     * (`formatTime`), while this one was `14:05`.
     */
    expect(conflictTimeLabel('2026-02-01T09:15:00Z')).toBe(formatTime(at));
  });

  it('перевірка вище не осліпне, якщо мову набору змінять', () => {
    /*
     * ⛔ A precondition of the previous test, stated aloud. Equality with
     * `formatTime` catches the return of an own `HH:MM` only as long as the suite's language
     * gives a notation DIFFERENT from two-digit 24-hour (under `en` this is
     * `9:15 AM`). If the suite's default ever becomes `ru` or `kz`, both notations
     * coincide, and that test would silently stop proving anything - so the condition
     * is checked separately and fails with an explanation rather than going quiet.
     */
    const handRolled = (at: Date): string =>
      `${String(at.getHours()).padStart(2, '0')}:${String(at.getMinutes()).padStart(2, '0')}`;

    const at = new Date('2026-02-01T09:15:00Z');

    expect(
      formatTime(at),
      'мова набору дає той самий запис, що й ручний ГГ:ХХ — рівність вище стала порожньою',
    ).not.toBe(handRolled(at));
  });

  it('невідомий момент лишається невідомим, а не стає «зараз»', () => {
    // ⛔ The MAIN assertion. The mutation "return current time instead of null"
    // breaks exactly this line - and it was also the server-side defect: the dialog
    // would show "their edit 14:02" on an edit nobody knows about.
    expect(conflictTimeLabel(null)).toBeNull();
    expect(conflictTimeLabel('не дата')).toBeNull();
  });
});
