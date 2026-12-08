import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, Radio, Select, TextInput } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { withTestDefaults } from '@/test/render';
import { Wizard } from '@/shared/ui/Wizard';

/**
 * ✎ fx-dialogs-lows (AC-3, AC-4): перший крок майстра з пошуковим `Select` — фокус на тіло кроку НЕ відкриває його
 * випадайку; `Radio.Group` — опис над варіантами (виняток із `dialogDefaults`: опис поля — під полем).
 * ⛔ Мутація: прибрати перевірку `combobox` у `focusFirstField` — перший тест червоний; прибрати `RadioGroup` із
 * `dialogComponents` — другий червоний.
 */
afterEach(() => {
  cleanup();
});

const labels = { back: 'Back', next: 'Next', review: 'Review' };

function Host({ firstSelect }: { readonly firstSelect: boolean }): JSX.Element {
  return (
    <MantineProvider theme={withTestDefaults(theme)}>
      <Wizard
        opened
        title="New thing"
        initialData={{}}
        steps={[
          {
            id: 'one',
            label: 'One',
            render: () =>
              firstSelect ? (
                <>
                  <Select label="Kind" data={['Alpha', 'Beta']} searchable />
                  <TextInput label="Name" />
                </>
              ) : (
                <TextInput label="Name" />
              ),
          },
        ]}
        summary={() => null}
        applyLabel="Create"
        labels={labels}
        onApply={vi.fn()}
        onClose={vi.fn()}
        onExitUnsaved={() => true}
      />
    </MantineProvider>
  );
}

describe('Wizard — перший фокус кроку', () => {
  it('перше поле — пошуковий Select: випадайка НЕ відкривається сама', async () => {
    render(<Host firstSelect />);

    const kind = await screen.findByRole('textbox', { name: 'Kind' });
    await waitFor(() => expect(screen.getByTestId('wizard-step-body')).toBeTruthy());
    await new Promise((resolve) => setTimeout(resolve, 150));

    // Фокус у пошуковий Select відкриває його випадайку — тому майстер у нього фокус сам не переносить.
    expect(document.activeElement).not.toBe(kind);
    expect(kind.getAttribute('aria-expanded')).not.toBe('true');
    expect(screen.queryByRole('option', { name: 'Alpha' })).toBeNull();
  });

  it('перше поле — звичайне: фокус у нього, як і доти', async () => {
    render(<Host firstSelect={false} />);

    const name = await screen.findByRole('textbox', { name: 'Name' });
    await waitFor(() => expect(document.activeElement).toBe(name));
  });
});

describe('dialogDefaults — Radio.Group', () => {
  it('опис над варіантами, а не під ними', () => {
    render(
      <MantineProvider theme={withTestDefaults(theme)}>
        <Radio.Group label="Mode" description="Pick how it runs">
          <Radio value="a" label="Auto" />
          <Radio value="b" label="Manual" />
        </Radio.Group>
      </MantineProvider>,
    );

    const description = screen.getByText('Pick how it runs');
    const first = screen.getByRole('radio', { name: 'Auto' });
    expect(description.compareDocumentPosition(first) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });
});
