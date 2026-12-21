import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, TextInput } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { Wizard } from '@/shared/ui/Wizard';

/**
 * A disabled primary button explains WHY (AC-2 of card `integ-fx-ui-dialogs-fields`; tester 06.12: A-26 «Reject
 * is disabled with an empty reason without a hint», A-18 «Next is disabled without a hint»).
 */

afterEach(() => {
  cleanup();
});

function described(button: HTMLElement): string {
  const holder = button.closest('[data-disabled-reason]');
  const ids = holder?.getAttribute('aria-describedby') ?? '';

  return ids
    .split(' ')
    .map((id) => document.getElementById(id)?.textContent ?? '')
    .join(' ');
}

describe('ReasonModal (A-26)', () => {
  it('порожня причина: кнопка вимкнена й пояснює поріг; набрана — пояснення зникає, вузол кнопки той самий', async () => {
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <ReasonModal opened title="Reject sheet" label="Reason" confirmLabel="Reject" minLength={5} onConfirm={vi.fn()} onClose={vi.fn()} />
      </MantineProvider>,
    );

    const reject = await screen.findByRole('button', { name: 'Reject' });
    expect(reject).toHaveProperty('disabled', true);
    expect(described(reject)).toContain('at least 5 characters');

    fireEvent.change(screen.getByRole('textbox', { name: /Reason/ }), { target: { value: 'wrong totals' } });
    await waitFor(() => expect(reject).toHaveProperty('disabled', false));
    expect(reject.isConnected).toBe(true);
    expect(reject.closest('[data-disabled-reason]')).toBeNull();
  });
});

describe('Wizard (A-18)', () => {
  it('Next вимкнений — з причиною кроку; без неї — загальне «заповніть крок»', async () => {
    const steps = (reason: boolean) => [
      {
        id: 'a',
        label: 'A',
        canNext: () => false,
        ...(reason ? { nextBlockedReason: () => 'Pick a project' } : {}),
        render: () => <TextInput label="Name" />,
      },
    ];
    const show = (reason: boolean) =>
      render(
        <MantineProvider theme={withTestDefaults(theme)}>
          <Wizard<{ n: string }>
            opened
            title="New document"
            initialData={{ n: '' }}
            steps={steps(reason)}
            summary={() => null}
            applyLabel="Create"
            labels={{ back: 'Back', next: 'Next', review: 'Review' }}
            onApply={vi.fn()}
            onClose={vi.fn()}
            onExitUnsaved={() => true}
          />
        </MantineProvider>,
      );

    show(true);
    expect(described(await screen.findByTestId('wizard-next'))).toContain('Pick a project');
    cleanup();

    show(false);
    expect(described(await screen.findByTestId('wizard-next'))).toContain('Complete this step to continue.');
  });
});
