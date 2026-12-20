import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Button, Group, MantineProvider, Modal, Text } from '@mantine/core';
import type { JSX, ReactNode } from 'react';
import { theme } from '@/shared/theme/theme';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';

/**
 * Rule `L6` (directive #15 §0): «An irreversible action → `ConfirmDialog` with the name
 * of the object in the title, a verb on the button, **focus on Cancel**; test:
 * `document.activeElement` = Cancel».
 *
 * ⛔ The proof that the behaviour did NOT exist is the first description below. It reproduces
 * a hand-assembled confirmation in the form in which it stands on the pages
 * today (`PeriodsPage.tsx` — archiving, `MethodologyVersionsPage.tsx` —
 * formula deletion): `<Modal>` + `<Text>` + `<Group>` with «Cancel» and a red
 * button, without `data-autofocus`. Measured: focus goes to the CROSS in the header
 * (`aria-label="Close"`), because the Mantine focus trap takes the first focusable
 * node in the DOM. That is, the `L6` promise is not kept there, and none of the 1800+
 * tests checked it.
 */

function mount(node: ReactNode): JSX.Element {
  return <MantineProvider theme={theme}>{node}</MantineProvider>;
}

/** The Mantine focus trap moves focus in a `setTimeout`, not synchronously. */
async function focusSettled(): Promise<void> {
  await waitFor(() => {
    expect(document.activeElement).not.toBe(document.body);
  });
}

afterEach(() => {
  cleanup();
});

describe('L6 — чому цей компонент узагалі потрібен', () => {
  it('рукозібране підтвердження (форма чинних сторінок) фокусує ХРЕСТИК, а не Cancel', async () => {
    render(
      mount(
        <Modal opened onClose={() => {}} title="Archive period 2026-09?">
          <Text size="sm" mb="sm">
            Archiving is irreversible.
          </Text>
          <Group justify="flex-end" mt="md">
            <Button variant="default" onClick={() => {}}>
              Cancel
            </Button>
            <Button color="statusError" onClick={() => {}}>
              Archive period
            </Button>
          </Group>
        </Modal>,
      ),
    );

    await focusSettled();

    /*
     * ⛔ The assertion is POSITIVE — it names exactly what is focused. «Not Cancel»
     * would stay green even when there is no dialog at all (lesson #384).
     */
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Close' }));
    expect(document.activeElement).not.toBe(screen.getByRole('button', { name: 'Cancel' }));
  });
});

describe('L6 — ConfirmModal: фокус стоїть на безпечній дії', () => {
  function renderConfirm(
    overrides: Partial<Parameters<typeof ConfirmModal>[0]> = {},
  ): { onConfirm: ReturnType<typeof vi.fn>; onClose: ReturnType<typeof vi.fn> } {
    const onConfirm = vi.fn();
    const onClose = vi.fn();

    render(
      mount(
        <ConfirmModal
          opened
          title="Delete role “Night shift”?"
          text="The role and its grants will be removed."
          verb="Delete role"
          cancelLabel="Cancel"
          onConfirm={onConfirm}
          onClose={onClose}
          {...overrides}
        />,
      ),
    );

    return { onConfirm, onClose };
  }

  it('ФВ-14.16: document.activeElement — саме кнопка Cancel', async () => {
    renderConfirm();
    await focusSettled();

    expect(document.activeElement).toBe(screen.getByTestId('confirm-cancel'));
    expect(screen.getByTestId('confirm-cancel')).toHaveProperty('textContent', 'Cancel');
  });

  it('Enter одразу після відкриття СКАСОВУЄ, а не виконує незворотне', async () => {
    const user = userEvent.setup();
    const { onConfirm, onClose } = renderConfirm();

    await focusSettled();
    await user.keyboard('{Enter}');

    // ⛔ This is why the rule exists. A dialog in which `Enter` performs
    // the irreversible is worse than no dialog: it creates a feeling
    // of protection that is not there.
    expect(onConfirm).toHaveBeenCalledTimes(0);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('хрестик лишається окремо названим («Close»), щоб не дублювати Cancel', async () => {
    renderConfirm();
    await focusSettled();

    expect(screen.getByRole('button', { name: 'Close' })).toBeDefined();
    expect(screen.getAllByRole('button', { name: 'Cancel' })).toHaveLength(1);
  });

  it('назва об’єкта в заголовку, дієслово на кнопці', async () => {
    renderConfirm();
    await focusSettled();

    expect(screen.getByText('Delete role “Night shift”?')).toBeDefined();
    expect(screen.getByTestId('confirm-verb').textContent).toBe('Delete role');
  });

  it('confirmDisabled блокує кнопку (передумова сервера), фокус лишається на Cancel', async () => {
    const user = userEvent.setup();
    const { onConfirm } = renderConfirm({ confirmDisabled: true });

    await focusSettled();

    // ⚠ The form from `PeriodsPage.tsx`: archiving is not allowed while there are open
    // periods (the server would answer `409 ECR-PRD-0409`).
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', true);
    expect(document.activeElement).toBe(screen.getByTestId('confirm-cancel'));

    await user.click(screen.getByTestId('confirm-verb'));
    expect(onConfirm).toHaveBeenCalledTimes(0);
  });

  it('дзеркало: без confirmDisabled кнопка активна', async () => {
    renderConfirm();
    await focusSettled();

    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', false);
  });

  it('підтвердження викликає onConfirm рівно раз', async () => {
    const user = userEvent.setup();
    const { onConfirm, onClose } = renderConfirm();

    await focusSettled();
    await user.click(screen.getByTestId('confirm-verb'));

    expect(onConfirm).toHaveBeenCalledTimes(1);
    expect(onClose).toHaveBeenCalledTimes(0);
  });
});

describe('ConfirmModal — наслідки (consequences)', () => {
  function renderWith(consequences: readonly (string | { text: string; note?: boolean })[]): void {
    render(
      mount(
        <ConfirmModal
          opened
          title="Close period 2026-09?"
          verb="Close period"
          cancelLabel="Cancel"
          consequences={consequences}
          onConfirm={() => {}}
          onClose={() => {}}
        />,
      ),
    );
  }

  it('порожній consequences[] НЕ дає порожнього списку (D15-06)', () => {
    renderWith([]);

    expect(screen.queryByTestId('confirm-consequences')).toBeNull();
    expect(screen.queryAllByRole('listitem')).toHaveLength(0);
  });

  it('дзеркало: наслідки є — список є, по рядку на кожен', () => {
    renderWith(['Sheets become read-only.', { text: 'Recalculation stops.', note: true }]);

    expect(screen.getByTestId('confirm-consequences')).toBeDefined();
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
    expect(screen.getByText('Sheets become read-only.')).toBeDefined();
  });

  // ✎ DOCUX (UI review 27.11, «Delete document…»): a marker inside the row + a full-width item wrapper = horizontal
  // scroll in the dialog. The marker goes outside, in the list indent (jsdom does not compute layout — the rule is what is checked).
  it('маркер наслідків — у відступі списку, не всередині рядка (без горизонтальної прокрутки)', () => {
    renderWith(['A very long consequence that must wrap inside the dialog instead of widening it.']);

    const list = screen.getByTestId('confirm-consequences');
    expect(list.style.listStylePosition).toBe('outside');
    expect(list.style.paddingInlineStart).toBe('var(--mantine-spacing-md)');
  });

  it('фокус лишається на Cancel і тоді, коли наслідки є', async () => {
    renderWith(['Sheets become read-only.']);
    await focusSettled();

    expect(document.activeElement).toBe(screen.getByTestId('confirm-cancel'));
  });
});

describe('ConfirmModal — typeToConfirm', () => {
  function renderTyped(): ReturnType<typeof vi.fn> {
    const onConfirm = vi.fn();

    render(
      mount(
        <ConfirmModal
          opened
          title="Delete registry “EQUIP”?"
          verb="Delete registry"
          cancelLabel="Cancel"
          typeToConfirm={{ value: 'EQUIP', label: 'Type EQUIP to confirm' }}
          onConfirm={onConfirm}
          onClose={() => {}}
        />,
      ),
    );

    return onConfirm;
  }

  it('кнопка вимкнена, доки назву не введено дослівно', async () => {
    const user = userEvent.setup();
    const onConfirm = renderTyped();

    await focusSettled();
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', true);

    await user.type(screen.getByTestId('confirm-type-to-confirm'), 'EQUI');
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', true);

    await user.type(screen.getByTestId('confirm-type-to-confirm'), 'P');
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', false);

    await user.click(screen.getByTestId('confirm-verb'));
    expect(onConfirm).toHaveBeenCalledTimes(1);
  });

  it('поле має ПІДПИС (ФВ-14.20), а не самий placeholder', async () => {
    renderTyped();
    await focusSettled();

    expect(screen.getByLabelText('Type EQUIP to confirm')).toBe(
      screen.getByTestId('confirm-type-to-confirm'),
    );
  });

  it('ФОКУС однаково на Cancel, а не в полі введення', async () => {
    renderTyped();
    await focusSettled();

    /*
     * ⛔ Exactly here `data-autofocus` is not replaced by «DOM order»: without
     * it the first focusable node of the body would be this `TextInput`, and the person
     * would land in the field before having read the title.
     */
    expect(document.activeElement).toBe(screen.getByTestId('confirm-cancel'));
    expect(document.activeElement).not.toBe(screen.getByTestId('confirm-type-to-confirm'));
  });

  it('без typeToConfirm поля немає взагалі, і кнопка одразу активна', async () => {
    render(
      mount(
        <ConfirmModal
          opened
          title="Delete registry “EQUIP”?"
          verb="Delete registry"
          cancelLabel="Cancel"
          onConfirm={() => {}}
          onClose={() => {}}
        />,
      ),
    );

    await focusSettled();

    expect(screen.queryByTestId('confirm-type-to-confirm')).toBeNull();
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', false);
  });
});

describe('ConfirmModal — попереднє введення не переїжджає в наступний діалог', () => {
  it('поле очищається при КОЖНОМУ відкритті', async () => {
    const user = userEvent.setup();

    function Host(): JSX.Element {
      return (
        <ConfirmModal
          opened={opened}
          title="Delete registry “EQUIP”?"
          verb="Delete registry"
          cancelLabel="Cancel"
          typeToConfirm={{ value: 'EQUIP', label: 'Type EQUIP to confirm' }}
          onConfirm={() => {}}
          onClose={() => {}}
        />
      );
    }

    let opened = true;
    const view = render(mount(<Host />));

    await focusSettled();
    await user.type(screen.getByTestId('confirm-type-to-confirm'), 'EQUIP');
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', false);

    opened = false;
    view.rerender(mount(<Host />));
    opened = true;
    view.rerender(mount(<Host />));

    await waitFor(() => {
      expect(screen.getByTestId('confirm-type-to-confirm')).toHaveProperty('value', '');
    });

    // ⛔ Otherwise the object name typed for the PREVIOUS deletion would make
    // the next button active before anyone has read the title.
    expect(screen.getByTestId('confirm-verb')).toHaveProperty('disabled', true);
  });
});
