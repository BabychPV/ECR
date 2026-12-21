import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import type { UnitRef } from '@/api/types';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import UnitConvertModal from '../UnitConvertModal';

// ⚠ The spinner (`usePendingLoading`) turns on after 100 ms of REAL time and disables the button: under CPU load the test
// would reach the second click only after it and would be green even without the handler guard. A person's double click is
// faster than 100 ms, so there is no spinner here — the proof is only about the handler.
vi.mock('@/features/common/usePendingLoading', () => ({ usePendingLoading: () => false }));

/**
 * B149: "Check a conversion" — one `POST /units/convert` per press (probe: CLOSED, base 826f654e4).
 *
 * No write happens here (only a calculation), the owner (`UnitsPage`) mounts the dialog only under `{converting !== null && …}`.
 * The handler already checks `convert.isPending`, so the second click of a double click sends nothing; a repeated press AFTER
 * the response is a legitimate re-check, not a defect.
 *
 * The test holds this: without `if (convert.isPending) return;` — red.
 */

const Units = [
  { code: 't', dimensionId: 1 },
  { code: 'kg', dimensionId: 1 },
] as unknown as UnitRef[];

/** Next tick: the mutation's `isPending` has already reached the render (this is how the second click of a double click arrives). */
async function nextTick(): Promise<void> {
  await act(async () => {
    await new Promise<void>((resolve) => setTimeout(resolve, 0));
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: UnitConvertModal — один запит на натиск', () => {
  it('подвійний клік «Convert» шле один POST', async () => {
    const server = holdWrites({ write: () => ({ body: { value: '1000', unit: 'kg' } }) });
    renderKeepMounted(<UnitConvertModal units={Units} initialFrom="t" onClose={() => undefined} />);

    fireEvent.click(screen.getByRole('textbox', { name: /units\.to/ }));
    fireEvent.click(await screen.findByRole('option', { name: 'kg', hidden: true }));
    const convert = screen.getByRole('button', { name: /units\.convert/ });
    await waitFor(() => {
      expect(convert).toHaveProperty('disabled', false);
    });

    fireEvent.click(convert);
    await waitFor(() => {
      expect(server.sent).toEqual(['POST /api/v1/units/convert']);
    });
    await nextTick();
    fireEvent.click(convert);
    await settle();
    expect(server.sent).toEqual(['POST /api/v1/units/convert']);

    server.release();
    expect(await screen.findByTestId('unit-convert-result')).toBeDefined();
  });
});
