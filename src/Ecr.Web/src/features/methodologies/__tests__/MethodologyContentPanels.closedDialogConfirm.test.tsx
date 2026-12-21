import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import {
  MethodologyBindingsPanel,
  MethodologyRequiredInputsPanel,
} from '@/features/methodologies/MethodologyContentPanels';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { holdReads } from '@/test/heldReads';

/**
 * B149 (group 3, "the body is removed together with the state"): the methodology edit dialogs (✎ 24.11: the required inputs and
 * bindings remain - the formula panels were removed from the interface) do not send `PUT` a second time.
 *
 * A probe on each (a real panel and dialog, the closed `Modal` stays in the DOM, the test supplies the responses):
 * - the window "still open": `onSuccess` waits for the panel list reread INSIDE the mutation - `isPending`
 *   holds, a click on "Save" is cut off by `if (save.isPending) return`;
 * - after closing (`editing = null`) the body `{editing !== null && …}` is removed in the same render - the button
 *   is detached. The request target is a snapshot of `editing` at the moment of the click, not state for later.
 * Verdict: CLOSED for both; this test is a regression.
 */

const Base = '/api/v1/methodologies/1';
const Version = `${Base}/versions/2`;

interface Case {
  readonly name: string;
  readonly panel: () => JSX.Element;
  readonly list: string;
  readonly item: unknown;
  readonly put: string;
}

const Cases: readonly Case[] = [
  {
    name: "обов'язковий вхід",
    panel: () => <MethodologyRequiredInputsPanel methodologyId={1} versionId={2} editable />,
    list: `${Version}/required-inputs`,
    item: { id: 1, columnDefId: 6017, columnCode: 'Qty', severity: 'Block', hintL10n: null, hasActiveBinding: true },
    put: `PUT ${Version}/required-inputs/6017`,
  },
  {
    name: "прив'язка",
    panel: () => <MethodologyBindingsPanel methodologyId={1} editable />,
    list: `${Base}/bindings`,
    item: {
      id: 1,
      tableDefId: 193,
      tableCode: 'Fuel',
      columnDefId: 6017,
      columnCode: 'Qty',
      outputCode: 'CO2',
      matchJson: '{}',
      isActive: true,
    },
    put: `PUT ${Base}/bindings/6017/CO2`,
  },
];

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: діалоги змісту версії методології — один PUT на відкриття', () => {
  it.each(Cases)('$name: ні під час перечитування, ні після закриття другого PUT немає', async (probe) => {
    const server = holdWrites({
      read: (url) => {
        if (url === probe.list) return [probe.item];
        return [];
      },
      write: () => ({ body: probe.item }),
    });
    const reads = holdReads((url) => url === probe.list);
    renderKeepMounted(probe.panel());

    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.editFormula⟧' }));
    const save = await screen.findByRole('button', { name: '⟦methodologies.save⟧' });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual([probe.put]);
    });

    // The server accepted; the mutation waits for the list reread - the dialog is still open.
    reads.arm();
    server.release();
    await waitFor(() => {
      expect(reads.waiting()).toBe(1);
    });
    expect(screen.getByRole('dialog')).not.toBeNull();
    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual([probe.put]);

    // Reread, the dialog is closed: the body is removed together with the button.
    reads.open();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
    expect(save.isConnected).toBe(false);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual([probe.put]);
  });
});
