import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { RegistrySyncPolicyModal } from '../RegistrySyncPolicyModal';

/**
 * B145b (KIT §6.9): a reference sync policy dialog that has already closed does not save the policy a second time: one
 * `PUT …/registry/policy` per opening.
 *
 * ⚠ Probe (previous agent, base d618ea1f6): in the product it is CLOSED: the sole owner (`SourceEntitiesTab`) mounts
 * the dialog conditionally, so after closing it is not in the tree. The dialog itself is OPEN: if the owner leaves it in the tree,
 * its own `Modal` stays ~200 ms in the DOM and the "Save" button sent a second PUT with the same policy. The protection in the
 * dialog itself is a second layer independent of the owner (a KIT rule with no known exceptions).
 *
 * Mutation proof: remove `!opened ||` in `RegistrySyncPolicyModal.tsx` → red
 * (`expected [ …(2) ] to deeply equal [ 'PUT /api/v1/sources/42/registry/policy' ]`).
 */
const Policy = {
  onMissingInSource: 'MarkOrphaned',
  validFromAttribute: null,
  validToAttribute: null,
  validToInclusive: false,
} as const;

function Host({ onSaved }: { readonly onSaved: () => void }): JSX.Element {
  const [opened, setOpened] = useState(true);

  return (
    <RegistrySyncPolicyModal
      entityId={42}
      entityLabel="STACK-1"
      current={Policy}
      opened={opened}
      onClose={() => setOpened(false)}
      onSaved={onSaved}
    />
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B145b: політика синхронізації, діалог що закрився (ще в DOM), не зберігає вдруге', () => {
  it('один PUT; клік по кнопці закритого діалогу нічого не шле', async () => {
    const server = holdWrites({ write: () => ({ body: { id: 42, registrySyncPolicy: Policy } }) });
    const onSaved = vi.fn();
    renderKeepMounted(<Host onSaved={onSaved} />);

    const save = document.querySelector<HTMLButtonElement>('[data-sync-policy-save]');
    if (save === null) throw new Error('кнопки «Save» немає');
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual(['PUT /api/v1/sources/42/registry/policy']);
    });

    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(onSaved).toHaveBeenCalledTimes(1);
    });

    // Click on the button of a dialog that has closed: it is still in the DOM.
    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(['PUT /api/v1/sources/42/registry/policy']);
    expect(onSaved).toHaveBeenCalledTimes(1);
  });
});
