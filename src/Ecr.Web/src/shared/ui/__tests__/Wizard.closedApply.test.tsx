import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Wizard, type WizardStep } from '@/shared/ui/Wizard';
import { keepMountedModalsTheme } from '@/test/keepMountedModals';

/**
 * B145b: a wizard that is already CLOSED (`opened = false`) but still in the DOM does not apply the action.
 *
 * ⛔ A class defect (the same as B145 in `ConfirmModal` / `ReasonModal`). `Wizard` sits on `Modal`, which
 * after `opened = false` stays in the DOM for ~200 ms (closing animation). By then the owner has already finished the action
 * (`api.close()` after the server response) and cleared the busy state, so the second click of a double click on `Apply`
 * called `onApply` a SECOND time - for "create" wizards that is a second create request. The guard is in
 * `Wizard` itself (the root for all its users): `apply` does nothing when the wizard is closed.
 *
 * ⚠ No dependence on time. `Wizard` is real; the `keepMountedModalsTheme` theme only keeps the closed
 * `Modal` in the DOM forever. `isConnected` is checked before each click on the closed wizard.
 *
 * Mutation proof: remove `if (!opened) return;` from `apply` in `Wizard.tsx` → red
 * (`expected "vi.fn()" to be called 1 times, but got 3 times`).
 */

interface Draft {
  readonly name: string;
}

const Labels = { back: 'Back', next: 'Next', review: 'Review', cancel: 'Cancel' } as const;

const Steps: readonly WizardStep<Draft>[] = [{ id: 'name', label: 'Details', render: () => <span>step</span> }];

afterEach(() => {
  cleanup();
});

describe('B145b: закритий майстер (ще в DOM) не застосовує', () => {
  it('відкритий застосовує раз; закритий — ні; відкритий знову — застосовує', () => {
    const onApply = vi.fn();
    const wizard = (opened: boolean): JSX.Element => (
      <MantineProvider theme={keepMountedModalsTheme}>
        <Wizard<Draft>
          opened={opened}
          title="New permit type"
          initialData={{ name: 'Water' }}
          steps={Steps}
          summary={(data) => data.name}
          applyLabel="Create type"
          labels={Labels}
          onApply={onApply}
          onClose={() => undefined}
          onExitUnsaved={() => true}
        />
      </MantineProvider>
    );
    const view = render(wizard(true));

    fireEvent.click(screen.getByTestId('wizard-next'));
    const button = screen.getByTestId('wizard-apply');
    fireEvent.click(button);
    expect(onApply).toHaveBeenCalledTimes(1);

    // The owner closed the wizard: `opened = false`, the `Apply` button is still in the DOM and not disabled.
    view.rerender(wizard(false));
    expect(button.isConnected).toBe(true);
    expect(button).toHaveProperty('disabled', false);
    fireEvent.click(button);
    fireEvent.click(button);
    expect(onApply).toHaveBeenCalledTimes(1);

    // Opened again (the wizard starts from the first step) - applying works: the guard does not "stick".
    view.rerender(wizard(true));
    fireEvent.click(screen.getByTestId('wizard-next'));
    const again = screen.getByTestId('wizard-apply');
    expect(again.isConnected).toBe(true);
    fireEvent.click(again);
    expect(onApply).toHaveBeenCalledTimes(2);
  });
});
