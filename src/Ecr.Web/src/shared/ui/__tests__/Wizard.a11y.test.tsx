import { describe, expect, it } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { TextInput } from '@mantine/core';
import type { JSX } from 'react';
import { Shell, Themes } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Wizard, type WizardStep } from '@/shared/ui/Wizard';

/**
 * Accessibility of `Wizard` in both themes (`FR-14.16`, `D-127`).
 *
 * ⛔ A separate file precisely here, not a row in `accessibility.part*.a11y.test.tsx`:
 * those scan ROUTES, while the wizard does not yet sit on any - the integrator
 * wires it in (`KitchenSinkPage`, step `UI-06`). Without this file the gates
 * `a11y (dark)`/`a11y (light)` would stay green WITHOUT seeing the new
 * component at all - i.e. "green" would mean "not checked".
 *
 * ⚠ TWO states are scanned, not one: a step with an error banner (a live
 * region `role="alert"` appears there and focus goes to the field) and the `Review` step. The state
 * "just opened" is the cheapest and the least telling.
 */

interface Draft {
  readonly name: string;
}

const steps: readonly WizardStep<Draft>[] = [
  {
    id: 'name',
    label: 'Details',
    hint: 'Shown in the list of versions.',
    render: ({ data, update }) => (
      <TextInput
        id="field-name"
        label="Name"
        value={data.name}
        onChange={(event) => update({ name: event.currentTarget.value })}
      />
    ),
    validate: (data) =>
      data.name.trim().length === 0 ? { message: 'Name is required.', focus: '#field-name' } : null,
  },
];

function mount(colorScheme: 'light' | 'dark'): JSX.Element {
  return (
    <Shell colorScheme={colorScheme}>
      <Wizard<Draft>
        opened
        title="Publish version 3"
        initialData={{ name: '' }}
        steps={steps}
        summary={(data) => <span>{data.name}</span>}
        reviewText="Check before publishing."
        applyLabel="Publish version"
        labels={{ back: 'Back', next: 'Next', review: 'Review', cancel: 'Cancel' }}
        onApply={() => {}}
        onClose={() => {}}
        onExitUnsaved={() => true}
      />
    </Shell>
  );
}

describe('Wizard — доступність', { timeout: 120_000 }, () => {
  for (const colorScheme of Themes) {
    it(`${colorScheme}: крок із банером помилки — без блокуючих порушень`, async () => {
      const user = userEvent.setup();
      render(mount(colorScheme));

      await waitFor(() => {
        expect(document.activeElement).not.toBe(document.body);
      });

      await user.click(screen.getByTestId('wizard-next'));
      expect(screen.getByTestId('wizard-step-error')).toBeDefined();

      const violations = await findViolations(screen.getByRole('dialog'));
      expect(violations, describeViolations(violations)).toHaveLength(0);

      cleanup();
    });

    it(`${colorScheme}: крок Review — без блокуючих порушень`, async () => {
      const user = userEvent.setup();
      render(mount(colorScheme));

      await waitFor(() => {
        expect(document.activeElement).not.toBe(document.body);
      });

      await user.type(screen.getByLabelText('Name'), 'Version 3');
      await user.click(screen.getByTestId('wizard-next'));
      expect(screen.getByTestId('wizard-summary')).toBeDefined();

      const violations = await findViolations(screen.getByRole('dialog'));
      expect(violations, describeViolations(violations)).toHaveLength(0);

      cleanup();
    });
  }
});
