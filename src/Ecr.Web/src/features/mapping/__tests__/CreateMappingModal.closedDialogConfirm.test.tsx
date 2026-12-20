import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CreateMappingModal } from '@/features/mapping/CreateMappingModal';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

/**
 * B145b: the "Create mapping" dialog that has already closed does not create the mapping a second time.
 *
 * ⛔ The hole (probe on base d618ea1f6, the real dialog): after the server's response the owner closes the dialog,
 * its own `Modal` stays ~200 ms in the DOM, the fields have the same values, the button is active. The second click
 * of a double click sent a second creation `POST` with the same body — a duplicate mapping.
 *
 * The protection is in the dialog itself: the button acts only in an open dialog and not during a request.
 *
 * Mutation proof: remove `!opened ||` in `CreateMappingModal.tsx` → red
 * (`expected 2 to be 1`).
 */

function Host({ onCreated }: { readonly onCreated: () => void }): JSX.Element {
  const [opened, setOpened] = useState(true);

  return <CreateMappingModal sourceEntityId={11} opened={opened} onClose={() => setOpened(false)} onCreated={onCreated} />;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B145b: Create mapping, що закрився (ще в DOM), не створює вдруге', () => {
  it('один POST; клік по кнопці закритого діалогу нічого не шле', async () => {
    const server = holdWrites({ write: () => ({ body: { id: 1 } }) });
    const onCreated = vi.fn();
    renderKeepMounted(<Host onCreated={onCreated} />);

    fireEvent.change(screen.getByLabelText('⟦mapping.createField⟧'), { target: { value: 'Unit1|Flow' } });
    fireEvent.change(screen.getByLabelText('⟦mapping.createTargetId⟧'), { target: { value: '42' } });
    const submit = screen.getByRole('button', { name: '⟦mapping.createSubmit⟧' });
    await waitFor(() => {
      expect(submit).toHaveProperty('disabled', false);
    });
    fireEvent.click(submit);
    await waitFor(() => {
      expect(server.sent).toHaveLength(1);
    });
    expect(server.sent[0]).toMatch(/^POST /);

    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(submit).toHaveProperty('disabled', false);
    });

    // A click on the button of the dialog that has closed: it is still in the DOM and not disabled.
    expect(submit.isConnected).toBe(true);
    fireEvent.click(submit);
    await settle();
    expect(server.sent.length).toBe(1);
    expect(onCreated).toHaveBeenCalledTimes(1);
  });
});
