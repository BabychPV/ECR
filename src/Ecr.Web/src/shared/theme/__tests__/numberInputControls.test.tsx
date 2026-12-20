import { describe, it, expect } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider, NumberInput } from '@mantine/core';
import { theme } from '../theme';

/** NumberInput arrows have no name (a11y) - the theme does not draw them; input works. */
describe('NumberInput: без безіменних стрілок', () => {
  it('тема ховає кнопки data-direction, поле вводу лишається', () => {
    const { container } = render(
      <MantineProvider theme={theme}>
        <NumberInput label="N" defaultValue={1} />
      </MantineProvider>,
    );

    expect(container.querySelector('[data-direction]')).toBeNull();
    const input = screen.getByRole('textbox', { name: 'N' });
    fireEvent.change(input, { target: { value: '5' } });
    expect((input as HTMLInputElement).value).toBe('5');
  });

  /*
      * D10: the removed ▲▼ (`a1afe830`) were a mouse duplicate of the keyboard. The value step remains
      * only with the ↑/↓ keys (`withKeyboardEvents`) - if the theme or the next Mantine update
      * disables it, the numeric field loses the step altogether.
   */
  it('крок значення клавішами ↑/↓ працює за темою (заміна прибраних стрілок)', () => {
    render(
      <MantineProvider theme={theme}>
        <NumberInput label="N" defaultValue={1} min={0} max={3} />
      </MantineProvider>,
    );

    const input = screen.getByRole('textbox', { name: 'N' }) as HTMLInputElement;
    input.focus();

    fireEvent.keyDown(input, { key: 'ArrowUp' });
    expect(input.value).toBe('2');

    fireEvent.keyDown(input, { key: 'ArrowDown' });
    fireEvent.keyDown(input, { key: 'ArrowDown' });
    expect(input.value).toBe('0');

        // The `min` bound holds from the keyboard too.
    fireEvent.keyDown(input, { key: 'ArrowDown' });
    expect(input.value).toBe('0');
  });
});