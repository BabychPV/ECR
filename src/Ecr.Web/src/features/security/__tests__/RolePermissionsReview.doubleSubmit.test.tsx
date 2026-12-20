import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import type { RolePermissionsPreview, RoleView } from '@/api/types';
import { RolePermissionsReview } from '@/features/security/RolePermissionsReview';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

// ⚠ The spinner (`usePendingLoading`) turns on after 100 ms of REAL time and disables the button: under CPU load the test
// would reach the second click already after it and would be green even without protection in the handler. A person's double click
// is faster than 100 ms, so there is no spinner here — the proof is about the handler only.
vi.mock('@/features/common/usePendingLoading', () => ({ usePendingLoading: () => false }));

/**
 * B149: "Review and save" of role rights — one `PUT /roles/{id}/permissions` per save.
 *
 * Probe (base 826f654e4):
 * - closing — CLOSED: the owner (`RoleBrowser`) mounts the review only under `{draft !== null && reviewing && …}` and removes it
 *   in `onSaved`; the review itself is `<Modal opened>` without a closed state;
 * - double click — OPEN: "Save" called `save.mutate` without checking `isPending`, and the spinner only after 100 ms
 *   (`usePendingLoading`): the second click (next tick) sent a second `PUT /api/v1/roles/11/permissions` with the same
 *   `If-Match` (the server would refuse with 409 "the set was changed" — after its own successful write).
 *
 * Mutation proof: remove `if (save.isPending) return;` in `RolePermissionsReview.tsx` → red
 * (`expected [ …(3) ] to deeply equal [ …(2) ]`).
 */

const Preview = 'POST /api/v1/roles/11/permissions/preview';
const Save = 'PUT /api/v1/roles/11/permissions';

const Role: RoleView = {
  id: 11,
  code: 'LandRestricted',
  nameL10n: { values: { en: 'Land restricted' } },
  isActive: true,
  isBuiltIn: false,
  permissions: ['Document.View'],
  dangerousPermissions: [],
};

const PreviewBody: RolePermissionsPreview = {
  roleId: 11,
  roleCode: 'LandRestricted',
  version: 'V1',
  current: ['Document.View'],
  added: ['Document.Edit'],
  removed: [],
  addedDangerous: [],
  users: [],
  groups: [],
};

/** Next tick: the mutation's `isPending` has already reached the render (this is how the second click of a double click arrives). */
async function nextTick(): Promise<void> {
  await act(async () => {
    await new Promise<void>((resolve) => setTimeout(resolve, 0));
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: RolePermissionsReview — один PUT на збереження', () => {
  it('подвійний клік шле один PUT; після успіху огляд знято з дерева', async () => {
    const server = holdWrites({ write: (_method, url) => (url.endsWith('/preview') ? { body: PreviewBody } : { status: 204 }) });

    // The owner (`RoleBrowser`) removes the review from the tree in `onSaved`.
    function Host(): JSX.Element | null {
      const [open, setOpen] = useState(true);

      return open ? (
        <RolePermissionsReview role={Role} base={['Document.View']} next={['Document.View', 'Document.Edit']} onClose={() => setOpen(false)} onSaved={() => setOpen(false)} />
      ) : null;
    }

    renderKeepMounted(<Host />);
    await waitFor(() => {
      expect(server.sent).toEqual([Preview]);
    });
    server.release();

    const save = await screen.findByRole('button', { name: /security\.savePermissions/ });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });

    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual([Preview, Save]);
    });
    await nextTick();
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual([Preview, Save]);

    server.release();
    await waitFor(() => {
      expect(save.isConnected).toBe(false);
    });
    expect(server.sent).toEqual([Preview, Save]);
  });
});
