import { useState, type JSX, type ReactNode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider, TextInput } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { Wizard, type WizardStep } from '@/shared/ui/Wizard';

/**
 * `Wizard` (directive no. 15 §2, layer 3; `KIT.md:374-376`).
 *
 * ⛔ BEHAVIOR is checked, not the presence of nodes. A test that mounts
 * the wizard and sees three `<div>`s would stay green over a wizard that lets you proceed
 * with an empty required field, loses the input on "Back", and closes
 * silently - i.e. over everything this component was written for.
 *
 * ⚠ Time ceilings are named explicitly, not tuned "so it doesn't fail": Mantine rendering
 * in jsdom costs real time (see `vite.config.ts` on `vmThreads` and
 * `src/test/setup.ts` on `nwsapi` recursion on `:modal`). Measured on this
 * machine: the longest describe here - "Apply checks ALL steps" - is ~2.5 s.
 */

interface Draft {
  readonly name: string;
  readonly scope: string;
}

const Labels = { back: 'Back', next: 'Next', review: 'Review', cancel: 'Cancel' } as const;

const EmptyDraft: Draft = { name: '', scope: '' };

/** Two content steps; the wizard adds `Review` ITSELF (`KIT.md:375`). */
function twoSteps(): readonly WizardStep<Draft>[] {
  return [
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
        data.name.trim().length === 0
          ? { message: 'Name is required.', focus: '#field-name' }
          : null,
    },
    {
      id: 'scope',
      label: 'Coverage',
      render: ({ data, update }) => (
        <TextInput
          id="field-scope"
          label="Scope"
          value={data.scope}
          onChange={(event) => update({ scope: event.currentTarget.value })}
        />
      ),
    },
  ];
}

interface HostSpies {
  readonly onApply: ReturnType<typeof vi.fn>;
  readonly onClose: ReturnType<typeof vi.fn>;
  readonly onExitUnsaved: ReturnType<typeof vi.fn>;
  readonly searches: string[];
}

/** Records the address search string on every render (for "state not in URL"). */
function LocationProbe({ into }: { into: string[] }): null {
  const { search } = useLocation();
  into.push(search);

  return null;
}

function renderWizard(
  options: {
    steps?: readonly WizardStep<Draft>[];
    summary?: (data: Draft) => ReactNode;
    reviewText?: string;
    exitAnswer?: boolean;
    cancelLabel?: string | undefined;
    danger?: boolean;
  } = {},
): HostSpies {
  const onApply = vi.fn();
  const onClose = vi.fn();
  const onExitUnsaved = vi.fn(() => options.exitAnswer ?? true);
  const searches: string[] = [];

  function Host(): JSX.Element {
    const [opened, setOpened] = useState(true);

    return (
      <Wizard<Draft>
        opened={opened}
        title="Publish version 3"
        initialData={EmptyDraft}
        steps={options.steps ?? twoSteps()}
        summary={options.summary ?? ((data) => <span>{`${data.name} / ${data.scope}`}</span>)}
        {...(options.reviewText === undefined ? {} : { reviewText: options.reviewText })}
        applyLabel="Publish version"
        {...(options.danger === undefined ? {} : { danger: options.danger })}
        labels={{ ...Labels, cancel: options.cancelLabel }}
        onApply={onApply}
        onClose={() => {
          onClose();
          setOpened(false);
        }}
        onExitUnsaved={onExitUnsaved}
      />
    );
  }

  render(
    <MantineProvider theme={theme}>
      <MemoryRouter>
        <LocationProbe into={searches} />
        <Host />
      </MemoryRouter>
    </MantineProvider>,
  );

  return { onApply, onClose, onExitUnsaved, searches };
}

/** Mantine's focus trap moves focus in a `setTimeout`, not synchronously. */
async function focusSettled(): Promise<void> {
  await waitFor(() => {
    expect(document.activeElement).not.toBe(document.body);
  });
}

function currentStepId(): string | null {
  return screen.getByTestId('wizard-step-body').getAttribute('data-step-id');
}

afterEach(() => {
  cleanup();
});

describe('Wizard — крок Review додається САМ', { timeout: 20_000 }, () => {
  it('після останнього описаного кроку йде Review з тим, що ввели', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();

    // ⛔ `steps` describes TWO steps, the strip has THREE - the third was added by the wizard
    // itself. If it had to be described, this line would be `2`.
    expect(
      within(screen.getByTestId('wizard-steps')).getAllByText(/Details|Coverage|Review/),
    ).toHaveLength(3);
    expect(currentStepId()).toBe('name');

    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));

    expect(currentStepId()).toBe('scope');
    await user.type(screen.getByLabelText('Scope'), 'Boilers');
    await user.click(screen.getByTestId('wizard-next'));

    // ⛔ Main point: Review shows EXACTLY what was entered, not the heading «Review» and
    // emptiness. The summary before applying is the only thing the wizard exists for
    // differs from the form.
    expect(currentStepId()).toBe('review');
    expect(screen.getByTestId('wizard-summary').textContent).toBe('Version 3 / Boilers');

    // There is no «Next» button on Review - there is the apply verb instead.
    expect(screen.queryByTestId('wizard-next')).toBeNull();
    expect(screen.getByTestId('wizard-apply').textContent).toBe('Publish version');
  });

  it('D15-06: порожній підсумок НЕ дає порожньої рамки', async () => {
    const user = userEvent.setup();
    renderWizard({ summary: () => null });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-next'));

    expect(currentStepId()).toBe('review');
    expect(screen.queryByTestId('wizard-summary')).toBeNull();
  });

  it('дзеркало: підсумок є — рамка є', async () => {
    const user = userEvent.setup();
    renderWizard({ summary: () => <span>Something</span> });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-next'));

    expect(screen.getByTestId('wizard-summary').textContent).toBe('Something');
  });
});

describe('Wizard — validate не пускає далі й пояснює В КРОЦІ', { timeout: 20_000 }, () => {
  it('порожнє обов’язкове поле лишає на місці й малює банер саме тут', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.click(screen.getByTestId('wizard-next'));

    // ⛔ It did not let through.
    expect(currentStepId()).toBe('name');

    // ⛔ The banner is INSIDE the step body, not somewhere on the screen: a toast lives outside
    // the dialog, disappears on its own and has no link to the field that needs fixing.
    const banner = screen.getByTestId('wizard-step-error');
    expect(banner.textContent).toContain('Name is required.');
    expect(screen.getByTestId('wizard-step-body').contains(banner)).toBe(true);

    // ⚠ `role="alert"` - the screen reader announces it immediately (`Banner`, tone `danger`).
    expect(banner.getAttribute('role')).toBe('alert');
  });

  it('L9: фокус переходить на перше хибне поле кроку', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.click(screen.getByTestId('wizard-next'));

    await waitFor(() => {
      expect(document.activeElement).toBe(screen.getByLabelText('Name'));
    });
  });

  it('дзеркало: заповнене поле пускає далі й банера не лишає', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));

    expect(currentStepId()).toBe('scope');
    expect(screen.queryByTestId('wizard-step-error')).toBeNull();
  });

  it('fx-admin-polish-2 AC-1: введення в поле знімає застарілий банер кроку', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.click(screen.getByTestId('wizard-next'));
    expect(screen.getByTestId('wizard-step-error')).toBeDefined();

    await user.type(screen.getByLabelText('Name'), 'V');
    expect(screen.queryByTestId('wizard-step-error')).toBeNull();
  });

  it('банер не переїжджає на інший крок: «Назад» його знімає', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.click(screen.getByTestId('wizard-next'));
    expect(screen.getByTestId('wizard-step-error')).toBeDefined();

    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-back'));

    expect(currentStepId()).toBe('name');
    expect(screen.queryByTestId('wizard-step-error')).toBeNull();
  });
});

describe('Wizard — Apply перевіряє ВСІ кроки, а не лише останній', { timeout: 20_000 }, () => {
  /**
   * Step 1 depends on what is entered in step 2.
   *
   * ⚠ The scenario is not invented: «a version name cannot match the scope»,
   * «the document period must be within the template period» - the same in form.
   * Step 1 passes validation at the moment it is passed, and STOPS passing it
   * two steps later.
   */
  function crossSteps(): readonly WizardStep<Draft>[] {
    return [
      {
        id: 'name',
        label: 'Details',
        render: ({ data, update }) => (
          <TextInput
            id="field-name"
            label="Name"
            value={data.name}
            onChange={(event) => update({ name: event.currentTarget.value })}
          />
        ),
        validate: (data) =>
          data.name === data.scope
            ? { message: 'Name must differ from scope.', focus: '#field-name' }
            : null,
      },
      {
        id: 'scope',
        label: 'Coverage',
        render: ({ data, update }) => (
          <TextInput
            id="field-scope"
            label="Scope"
            value={data.scope}
            onChange={(event) => update({ scope: event.currentTarget.value })}
          />
        ),
      },
    ];
  }

  it('Apply повертає на перший крок, що більше не проходить, із банером і фокусом', async () => {
    const user = userEvent.setup();
    const { onApply } = renderWizard({ steps: crossSteps() });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'x');
    await user.click(screen.getByTestId('wizard-next'));

    // Here step 1 still passed: `name` = 'x', `scope` = ''.
    expect(currentStepId()).toBe('scope');
    await user.type(screen.getByLabelText('Scope'), 'x');
    await user.click(screen.getByTestId('wizard-next'));
    expect(currentStepId()).toBe('review');

    await user.click(screen.getByTestId('wizard-apply'));

    // ⛔ Applying did NOT happen, the wizard returned to where the problem is.
    expect(onApply).toHaveBeenCalledTimes(0);
    expect(currentStepId()).toBe('name');
    expect(screen.getByTestId('wizard-step-error').textContent).toContain(
      'Name must differ from scope.',
    );

    // ⛔ Focus is on a field of the step that was not in the DOM at the moment of the click:
    // that is exactly why setting focus lives in an effect, not in the handler.
    await waitFor(() => {
      expect(document.activeElement).toBe(screen.getByLabelText('Name'));
    });
  });

  it('дзеркало: усе проходить — onApply отримує зібрані дані', async () => {
    const user = userEvent.setup();
    const { onApply } = renderWizard({ steps: crossSteps() });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'x');
    await user.click(screen.getByTestId('wizard-next'));
    await user.type(screen.getByLabelText('Scope'), 'y');
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-apply'));

    expect(onApply).toHaveBeenCalledTimes(1);
    expect(onApply.mock.calls[0]?.[0]).toEqual({ name: 'x', scope: 'y' });
  });
});

describe('Wizard — «Назад» зберігає введене', { timeout: 20_000 }, () => {
  it('повернення на крок 1 показує те саме значення, а не порожнє поле', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    await user.type(screen.getByLabelText('Scope'), 'Boilers');
    await user.click(screen.getByTestId('wizard-back'));

    expect(currentStepId()).toBe('name');
    expect(screen.getByLabelText('Name')).toHaveProperty('value', 'Version 3');

    // ⛔ And step 2 did not lose its own either: go forward - the value is in place.
    await user.click(screen.getByTestId('wizard-next'));
    expect(screen.getByLabelText('Scope')).toHaveProperty('value', 'Boilers');
  });

  it('D15-06: на першому кроці кнопки «Назад» немає зовсім', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    expect(screen.queryByTestId('wizard-back')).toBeNull();

    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));

    expect(screen.getByTestId('wizard-back')).toBeDefined();
  });
});

describe('Wizard — стан кроків НЕ потрапляє в адресу', { timeout: 20_000 }, () => {
  it('після переходів вперед і назад пошуковий рядок не змінився', async () => {
    const user = userEvent.setup();
    const { searches } = renderWizard();

    await focusSettled();
    const before = window.location.search;

    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-back'));

    expect(currentStepId()).toBe('scope');

    /*
     * ⛔ Both sides: both the router address (`useLocation`) and the window address.
     * Checking only one of them would stay green over a wizard that writes
     * the step bypassing the router (`history.replaceState`) or, conversely, only into
     * the router's memory.
     */
    expect([...new Set(searches)]).toEqual(['']);
    expect(window.location.search).toBe(before);
  });
});

describe('Wizard — L1: одна primary-кнопка в діалозі', { timeout: 20_000 }, () => {
  function filledButtons(): HTMLElement[] {
    return within(screen.getByRole('dialog'))
      .getAllByRole('button')
      .filter((button) => button.getAttribute('data-variant') === 'filled');
  }

  it('на кроці введення — рівно одна (Next)', async () => {
    renderWizard();
    await focusSettled();

    const filled = filledButtons();
    expect(filled).toHaveLength(1);
    expect(filled[0]).toBe(screen.getByTestId('wizard-next'));
  });

  it('на Review — рівно одна (Apply), і вона не додається до Next', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));

    // On an intermediate step there are three buttons (Back, Cancel, Next) - and only one is filled.
    expect(filledButtons()).toHaveLength(1);

    await user.click(screen.getByTestId('wizard-next'));

    const filled = filledButtons();
    expect(filled).toHaveLength(1);
    expect(filled[0]).toBe(screen.getByTestId('wizard-apply'));
  });

  it('danger фарбує саме кнопку застосування, не додаючи другої primary', async () => {
    const user = userEvent.setup();
    renderWizard({ danger: true });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    await user.click(screen.getByTestId('wizard-next'));

    expect(filledButtons()).toHaveLength(1);
    expect(screen.getByTestId('wizard-apply').getAttribute('data-variant')).toBe('filled');
  });
});

describe('Wizard — вихід із незбереженим', { timeout: 20_000 }, () => {
  it('нічого не введено — закривається одразу, обробника не турбує', async () => {
    const user = userEvent.setup();
    const { onClose, onExitUnsaved } = renderWizard();

    await focusSettled();
    await user.click(screen.getByTestId('wizard-cancel'));

    // ⚠ A question on an empty wizard - the same habit of answering «yes» without
    // reading, which `UnsavedGuard.tsx` talks about.
    expect(onExitUnsaved).toHaveBeenCalledTimes(0);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('є введене — питає обробника і повідомляє, де саме стоїть майстер', async () => {
    const user = userEvent.setup();
    const { onClose, onExitUnsaved } = renderWizard();

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-cancel'));

    expect(onExitUnsaved).toHaveBeenCalledTimes(1);
    expect(onExitUnsaved.mock.calls[0]?.[0]).toEqual({
      stepId: 'name',
      stepIndex: 0,
      data: { name: 'Version 3', scope: '' },
    });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('обробник сказав «ні» — майстер ЛИШАЄТЬСЯ відкритим із введеним', async () => {
    const user = userEvent.setup();
    const { onClose, onExitUnsaved } = renderWizard({ exitAnswer: false });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-cancel'));

    expect(onExitUnsaved).toHaveBeenCalledTimes(1);

    // ⛔ Here it is: there is no silent close. The data is in place.
    expect(onClose).toHaveBeenCalledTimes(0);
    expect(screen.getByLabelText('Name')).toHaveProperty('value', 'Version 3');
  });

  it('Esc іде тим самим шляхом, що й «Скасувати»', async () => {
    const user = userEvent.setup();
    const { onClose, onExitUnsaved } = renderWizard({ exitAnswer: false });

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.keyboard('{Escape}');

    await waitFor(() => {
      expect(onExitUnsaved).toHaveBeenCalledTimes(1);
    });
    expect(onClose).toHaveBeenCalledTimes(0);
  });
});

describe('Wizard — фокус і підписи', { timeout: 20_000 }, () => {
  // ✎ A-18 (tester 06.12, «no initial focus»): focus goes through the NAMED step body into its first field.
  it('фокус при відкритті — у першому полі НАЗВАНОГО тіла кроку, а не на хрестику', async () => {
    renderWizard();
    await focusSettled();

    const body = screen.getByTestId('wizard-step-body');
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText('Name')));
    expect(body.contains(document.activeElement)).toBe(true);
    expect(document.activeElement).not.toBe(screen.getByRole('button', { name: 'Close' }));

    // The region is named - the screen reader announces the step label, not «group».
    const labelId = body.getAttribute('aria-labelledby');
    expect(labelId).not.toBeNull();
    expect(document.getElementById(labelId ?? '')?.textContent).toBe('Details');
  });

  it('поточний крок у смузі позначений aria-current="step" — рівно один', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    const strip = screen.getByTestId('wizard-steps');
    expect(strip.querySelectorAll('[aria-current="step"]')).toHaveLength(1);
    expect(strip.querySelector('[aria-current="step"]')?.textContent).toBe('Details');

    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));

    expect(strip.querySelectorAll('[aria-current="step"]')).toHaveLength(1);
    expect(strip.querySelector('[aria-current="step"]')?.textContent).toBe('Coverage');
  });

  it('D15-06: підказки немає — рядка немає', async () => {
    const user = userEvent.setup();
    renderWizard();

    await focusSettled();
    expect(screen.getByText('Shown in the list of versions.')).toBeDefined();

    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));

    // The `scope` step has no `hint` set.
    expect(screen.queryByText('Shown in the list of versions.')).toBeNull();
  });

  it('підпис «Скасувати» за замовчуванням іде через каталог, а не зашитий рядком', async () => {
    renderWizard({ cancelLabel: undefined });
    await focusSettled();

    /*
     * ⚠ The catalog is not loaded in a component test, so `t()` honestly
     * returns the MARKED key (`shared/i18n`, `Missing`). That is exactly what is
     * proven here: the label comes from the key `common.cancel` (the only
     * suitable one in `09-seed.sql`), not from a literal in the code - a literal
     * would give a word here, not brackets.
     */
    expect(screen.getByTestId('wizard-cancel').textContent).toBe('⟦common.cancel⟧');
  });
});

describe('Wizard — повторне відкриття не тягне попереднє введення', { timeout: 20_000 }, () => {
  function Host(): JSX.Element {
    const [opened, setOpened] = useState(true);

    return (
      <>
        <button type="button" onClick={() => setOpened(true)}>
          Open
        </button>
        <Wizard<Draft>
          opened={opened}
          title="Publish version 3"
          initialData={EmptyDraft}
          steps={twoSteps()}
          summary={(data) => <span>{data.name}</span>}
          applyLabel="Publish version"
          labels={Labels}
          onApply={() => {}}
          onClose={() => setOpened(false)}
          onExitUnsaved={() => true}
        />
      </>
    );
  }

  it('крок і дані скидаються при КОЖНОМУ відкритті', async () => {
    const user = userEvent.setup();
    render(
      <MantineProvider theme={theme}>
        <Host />
      </MantineProvider>,
    );

    await focusSettled();
    await user.type(screen.getByLabelText('Name'), 'Version 3');
    await user.click(screen.getByTestId('wizard-next'));
    expect(currentStepId()).toBe('scope');

    await user.click(screen.getByTestId('wizard-cancel'));
    await waitFor(() => {
      expect(screen.queryByTestId('wizard-step-body')).toBeNull();
    });

    await user.click(screen.getByRole('button', { name: 'Open' }));

    /*
     * ⛔ `focusSettled()` is NOT suitable here, and that is exactly why the test went red on
     * CI while staying green locally. Its condition is «focus is no longer on `body`», and
     * after clicking «Open» focus is held by the button itself, i.e. the wait
     * returns IMMEDIATELY - before Mantine finishes drawing the modal body.
     * Locally the redraw manages in the same tick, on a slower
     * agent it does not, and `getByTestId` fails on an empty `mantine-Modal-root`.
     *
     * ⚠ The assertion did not weaken from this: `waitFor` repeats the COMPARISON itself.
     * If the wizard kept the previous step, `currentStepId()` would return
     * `'scope'` until the timeout - and the case would fail, as it should.
     */
    await waitFor(() => {
      // ⛔ Otherwise the parameters of the PREVIOUS publication would carry over into the next one.
      expect(currentStepId()).toBe('name');
    });

    await focusSettled();
    expect(screen.getByLabelText('Name')).toHaveProperty('value', '');
  });
});

describe('Wizard — помилки опису падають у розробці, а не мовчать', { timeout: 20_000 }, () => {
  /*
   * ⚠ React prints a caught render exception to the console - this is React's own
   * noise, not a test signal; it is silenced for the duration of the describe so it is not read as
   * a failure.
   */
  let consoleError: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    consoleError = vi.spyOn(console, 'error').mockImplementation(() => {});
  });

  afterEach(() => {
    consoleError.mockRestore();
  });

  function mountWith(steps: readonly WizardStep<Draft>[]): void {
    render(
      <MantineProvider theme={theme}>
        <Wizard<Draft>
          opened
          title="Publish version 3"
          initialData={EmptyDraft}
          steps={steps}
          summary={() => null}
          applyLabel="Publish version"
          labels={Labels}
          onApply={() => {}}
          onClose={() => {}}
          onExitUnsaved={() => true}
        />
      </MantineProvider>,
    );
  }

  it('крок із зарезервованим id "review" — виняток, а не другий крок із тим самим іменем', () => {
    expect(() =>
      mountWith([
        { id: 'review', label: 'Mine', render: () => <span>x</span> },
      ]),
    ).toThrow(/review/);
  });

  it('майстер без кроків — виняток із вказівкою на ConfirmDialog', () => {
    expect(() => mountWith([])).toThrow(/ConfirmDialog/);
  });

  it('дзеркало: звичайний опис монтується без винятку', () => {
    expect(() => mountWith(twoSteps())).not.toThrow();
  });
});
