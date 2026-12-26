import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { UnitEditModal } from '@/features/units/UnitEditModal';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { holdReads } from '@/test/heldReads';

/**
 * B149 (group 3, "the body is removed together with the state"): editing a unit does not send `PUT` twice.
 *
 * Probe (a real dialog, the closed `Modal` stays in the DOM, the test gives the responses):
 * - the "still open" window: `onSuccess` waits for `invalidateQueries(units.all)` INSIDE the mutation (the dialog's
 *   own unit is refetched too) — `isPending` holds, the `loading` button → `disabled`, the click does not reach the handler;
 * - after closing (`unitId = null`) the form `{unitId !== null && …}` is removed in the same render — the button
 *   is detached.
 * Verdict: CLOSED; this test is a regression.
 */

const Lb = {
  id: 5,
  code: 'lb',
  symbolL10n: { en: 'lb' },
  nameL10n: { en: 'Pound' },
  dimensionId: 1,
  isBase: false,
  factorToBase: '0.4535923700',
  offsetToBase: '0.0000000000',
  limits: { min: null, max: null },
  rowVersion: 'v1',
};

function Host(): JSX.Element {
  const [unitId, setUnitId] = useState<number | null>(5);

  return <UnitEditModal unitId={unitId} code="lb" onClose={() => setUnitId(null)} />;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: правка одиниці — один PUT на відкриття', () => {
  it('ні під час перечитування (діалог відкритий), ні після закриття другого PUT немає', async () => {
    const server = holdWrites({
      read: (url) => (url === '/api/v1/units/5' ? Lb : url === '/api/v1/units/5/usage' ? { total: 0, items: [] } : {}),
      write: () => ({ body: Lb }),
    });
    const reads = holdReads((url) => url.startsWith('/api/v1/units/5'));
    renderKeepMounted(<Host />);

    fireEvent.change(await screen.findByLabelText(/units\.symbol/), { target: { value: 'pound' } });
    const save = screen.getByRole('button', { name: '⟦common.save⟧' });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual(['PUT /api/v1/units/5']);
    });

    // The server responded; the mutation waits for the unit refetch — the dialog is still open.
    reads.arm();
    server.release();
    await waitFor(() => {
      expect(reads.waiting()).toBeGreaterThan(0);
    });
    expect(screen.getByRole('dialog')).not.toBeNull();
    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(['PUT /api/v1/units/5']);

    // Refetched, the dialog is closed: the form is removed together with the button.
    reads.open();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
    expect(save.isConnected).toBe(false);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(['PUT /api/v1/units/5']);
  });
});
