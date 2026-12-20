import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { keepMountedModalsTheme } from '@/test/keepMountedModals';

/**
 * B145: a confirmation dialog that is already CLOSED (`opened = false`) but still in the DOM does not perform the action.
 *
 * ⛔ A class defect. After `opened = false` a `Modal` stays in the DOM for ~200 ms (closing animation), and the confirm
 * button kept calling `onConfirm`. By then the owner had already finished the action and cleared the busy flag, so
 * the second click of a double click, slower than the server response, performed the action A SECOND TIME — without
 * confirmation and possibly already on a different object. The protection is in `ConfirmModal` / `ReasonModal` themselves
 * (the root of the class); the wrappers in `features/workflow/lazyDialogs.tsx` are the second layer.
 *
 * ⚠ No dependence on time. The components are REAL; the `keepMountedModalsTheme` theme merely keeps a closed
 * `Modal` in the DOM forever, so «a click on a closing dialog» does not race with the animation timer.
 * `button.isConnected` is checked before each such click: a click on a detached node would not have reached
 * React, and the test would be green about nothing.
 *
 * Mutation proofs (restore `onClick={onConfirm}` / `onClick={() => onConfirm(reason.trim())}`):
 * - `ConfirmModal.tsx` → red «ConfirmModal: …» (`expected "vi.fn()" to be called 1 times, but got 3 times`);
 * - `ReasonModal.tsx` → red «ReasonModal: …» (the same message).
 */

afterEach(() => {
  cleanup();
});

describe('B145: закритий діалог (ще в DOM) не підтверджує', () => {
  it('ConfirmModal: відкритий підтверджує раз; закритий — ні; відкритий знову — підтверджує', () => {
    const onConfirm = vi.fn();
    const dialog = (opened: boolean): JSX.Element => (
      <MantineProvider theme={keepMountedModalsTheme}>
        <ConfirmModal
          opened={opened}
          title="Delete role “Night shift”?"
          verb="Delete role"
          cancelLabel="Cancel"
          onConfirm={onConfirm}
          onClose={() => undefined}
        />
      </MantineProvider>
    );
    const view = render(dialog(true));
    const button = screen.getByTestId('confirm-verb');

    fireEvent.click(button);
    expect(onConfirm).toHaveBeenCalledTimes(1);

    // The owner closed the dialog: `opened = false`, the button is still in the DOM and not disabled.
    view.rerender(dialog(false));
    expect(button.isConnected).toBe(true);
    expect(button).toHaveProperty('disabled', false);
    fireEvent.click(button);
    fireEvent.click(button);
    expect(onConfirm).toHaveBeenCalledTimes(1);

    // Opened again — confirmation works (the protection does not «stick»).
    view.rerender(dialog(true));
    expect(button.isConnected).toBe(true);
    fireEvent.click(button);
    expect(onConfirm).toHaveBeenCalledTimes(2);
  });

  it('ReasonModal: відкритий підтверджує раз із причиною; закритий — ні; відкритий знову — підтверджує', () => {
    const onConfirm = vi.fn();
    const dialog = (opened: boolean): JSX.Element => (
      <MantineProvider theme={keepMountedModalsTheme}>
        <ReasonModal
          opened={opened}
          title="Reject sheet"
          label="Reason"
          confirmLabel="Reject"
          onConfirm={onConfirm}
          onClose={() => undefined}
        />
      </MantineProvider>
    );
    const view = render(dialog(true));
    const reason = screen.getByRole('textbox', { name: /Reason/ });
    const button = screen.getByRole('button', { name: 'Reject' });

    fireEvent.change(reason, { target: { value: '  wrong totals  ' } });
    fireEvent.click(button);
    expect(onConfirm).toHaveBeenCalledTimes(1);
    expect(onConfirm).toHaveBeenLastCalledWith('wrong totals');

    // The owner closed the dialog: the reason is still in the field, the button is still in the DOM and not disabled.
    view.rerender(dialog(false));
    expect(button.isConnected).toBe(true);
    expect(button).toHaveProperty('disabled', false);
    fireEvent.click(button);
    fireEvent.click(button);
    expect(onConfirm).toHaveBeenCalledTimes(1);

    // Opened again: the field is cleared (as before), a new reason — a new confirmation.
    view.rerender(dialog(true));
    expect(button.isConnected).toBe(true);
    expect(button).toHaveProperty('disabled', true);
    fireEvent.change(reason, { target: { value: 'second' } });
    fireEvent.click(button);
    expect(onConfirm).toHaveBeenCalledTimes(2);
    expect(onConfirm).toHaveBeenLastCalledWith('second');
  });
});
