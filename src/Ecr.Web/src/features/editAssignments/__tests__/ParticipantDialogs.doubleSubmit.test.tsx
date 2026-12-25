import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { EditAssignmentsDrawer } from '@/features/editAssignments/EditAssignmentsDrawer';
import { OwnerTransferModal, ParticipantModal } from '@/features/editAssignments/ParticipantDialogs';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { January, February } from './fixture';

// ⚠ The spinner (`usePendingLoading`) turns on after 100 ms of REAL time and disables the button: under CPU load the test
// would reach the second click after it and would be green even without protection in the handler. A person's double click is
// faster than 100 ms, so there is no spinner here — the proof is only about the handler.
vi.mock('@/features/common/usePendingLoading', () => ({ usePendingLoading: () => false }));

/**
 * B149: «Add participant» and «Transfer ownership» — one request per opening.
 *
 * Probe at the owner level (`EditAssignmentsDrawer`, base 826f654e4):
 * - closing — CLOSED: the owner removes both dialogs from the tree (`{participantOpen ? … : null}`), the button is detached;
 * - double click — OPEN: the button handler did not look at `isPending`, and the spinner turns on only after 100 ms
 *   (`usePendingLoading`), so the second click (next tick) sent a second `POST …/edit-assignments` / `POST …/owner`.
 *
 * Protection — in the dialogs (`if (!opened || isPending …) return;`).
 *
 * Second layer — `!opened` in the same handlers: the third test keeps the dialogs closed in the DOM (mutation: remove
 * `!opened ||` from both → red `expected "vi.fn()" to not be called at all, but actually been called 1 times`).
 *
 * Mutation proofs: remove `|| isPending` from the «Grant» / «Transfer» handler in `ParticipantDialogs.tsx` → the red
 * corresponding test (`expected [ …(2) ] to deeply equal [ Array(1) ]` /
 * `… to deeply equal [ 'POST /api/v1/documents/42/owner' ]`).
 */

const Upsert = 'POST /api/v1/documents/42/edit-assignments';
const Transfer = 'POST /api/v1/documents/42/owner';

function read(url: string): unknown {
  if (url.endsWith('/api/v1/me')) {
    return {
      denies: [], grants: { 'Project:7': 'Write' }, isSimulation: false, language: 'en', mustChangePassword: false,
      permissions: ['Document.View'], simulatedForUserId: null, userId: 1, userName: 'owner',
    };
  }
  if (url.includes('/edit-assignments/candidates')) return { items: [{ userId: 11, displayName: 'Koval' }], part: null };
  if (url.endsWith('/edit-assignments')) return { ownerDisplayName: 'Owner Olena', canManage: true, canReview: true, canTransferOwner: true, assignments: [January, February] };

  return [];
}

function write(_method: string, url: string): { body: unknown } {
  return url.endsWith('/owner')
    ? { body: { documentId: 42, ownerUserId: 11, ownerDisplayName: 'Koval', previousOwnerUserId: 1 } }
    : { body: { ...January, id: 99 } };
}

/** Next tick: the mutation's `isPending` has already reached the render (this is how the second click of a double click arrives). */
async function nextTick(): Promise<void> {
  await act(async () => {
    await new Promise<void>((resolve) => setTimeout(resolve, 0));
  });
}

async function pickKoval(container: HTMLElement): Promise<void> {
  fireEvent.change(within(container).getByLabelText('⟦editAssign.participant.who⟧'), { target: { value: 'Ko' } });
  fireEvent.click(await within(container).findByRole('button', { name: 'Koval' }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: діалоги учасника й власника — один запит на відкриття', () => {
  it('Add participant: подвійний клік шле один POST; після успіху діалог знято з дерева', async () => {
    const server = holdWrites({ read, write });
    renderKeepMounted(<EditAssignmentsDrawer documentId={42} sheets={[]} />, '/?panel=edit-assignments');

    fireEvent.click(await screen.findByTestId('add-participant'));
    const modal = await screen.findByTestId('participant-modal');
    await pickKoval(modal);
    const grant = within(modal).getByRole('button', { name: '⟦editAssign.participant.grant⟧' });

    fireEvent.click(grant);
    await waitFor(() => {
      expect(server.sent).toEqual([Upsert]);
    });
    await nextTick();
    fireEvent.click(grant);
    await settle();
    expect(server.sent).toEqual([Upsert]);

    server.release();
    await waitFor(() => {
      expect(grant.isConnected).toBe(false);
    });
    expect(server.sent).toEqual([Upsert]);
  });

  it('Transfer ownership: подвійний клік шле один POST; після успіху діалог знято з дерева', async () => {
    const server = holdWrites({ read, write });
    renderKeepMounted(<EditAssignmentsDrawer documentId={42} sheets={[]} />, '/?panel=edit-assignments');

    fireEvent.click(await screen.findByTestId('transfer-owner'));
    const modal = await screen.findByTestId('owner-transfer-modal');
    await pickKoval(modal);
    const confirm = within(modal).getByRole('button', { name: '⟦editAssign.owner.confirm⟧' });

    fireEvent.click(confirm);
    await waitFor(() => {
      expect(server.sent).toEqual([Transfer]);
    });
    await nextTick();
    fireEvent.click(confirm);
    await settle();
    expect(server.sent).toEqual([Transfer]);

    server.release();
    await waitFor(() => {
      expect(confirm.isConnected).toBe(false);
    });
    expect(server.sent).toEqual([Transfer]);
  });

  // Second layer (does not depend on the owner): a dialog left in the tree closed submits nothing.
  it('закриті ParticipantModal / OwnerTransferModal (ще в DOM) не викликають onSubmit', async () => {
    holdWrites({ read });
    const grant = vi.fn();
    const transfer = vi.fn();

    function Host(): JSX.Element {
      const [opened, setOpened] = useState(true);

      return (
        <>
          <ParticipantModal opened={opened} documentId={42} sheets={[]} isPending={false} error={null} onSubmit={grant} onClose={() => setOpened(false)} />
          <OwnerTransferModal opened={opened} documentId={42} isPending={false} error={null} onSubmit={transfer} onClose={() => setOpened(false)} />
          <button type="button" onClick={() => setOpened(false)}>
            close both
          </button>
        </>
      );
    }

    renderKeepMounted(<Host />);
    await pickKoval(await screen.findByTestId('participant-modal'));
    await pickKoval(await screen.findByTestId('owner-transfer-modal'));
    const grantButton = within(screen.getByTestId('participant-modal')).getByRole('button', { name: '⟦editAssign.participant.grant⟧' });
    const transferButton = within(screen.getByTestId('owner-transfer-modal')).getByRole('button', { name: '⟦editAssign.owner.confirm⟧' });

    fireEvent.click(screen.getByRole('button', { name: 'close both' }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });

    expect(grantButton.isConnected && transferButton.isConnected).toBe(true);
    fireEvent.click(grantButton);
    fireEvent.click(transferButton);
    await settle();
    expect(grant).not.toHaveBeenCalled();
    expect(transfer).not.toHaveBeenCalled();
  });
});
