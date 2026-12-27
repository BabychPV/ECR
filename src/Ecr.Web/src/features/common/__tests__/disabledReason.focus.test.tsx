import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { Button, MantineProvider } from '@mantine/core';
import { FieldRowActions } from '@/shared/ui/FieldRow';
import { DisabledReason } from '../DisabledReason';

const show = (reason: string | null, onClick: () => void) => (
  <MantineProvider>
    <DisabledReason reason={reason}>
      <Button onClick={onClick}>Save</Button>
    </DisabledReason>
  </MantineProvider>
);

describe('a button that goes off while the person stands on it', () => {
  it('keeps the focus, says why, and comes back as the same button', () => {
    const onClick = vi.fn();
    const { rerender } = render(show(null, onClick));
    const button = screen.getByRole('button', { name: 'Save' });
    button.focus();
    expect(button.hasAttribute('aria-describedby')).toBe(false);

    rerender(show('Nothing has changed', onClick));
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Save' }));
    expect(document.getElementById(document.activeElement?.getAttribute('aria-describedby') ?? '')?.textContent).toBe('Nothing has changed');
    expect(document.activeElement?.getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(document.activeElement!);
    expect(onClick).not.toHaveBeenCalled();

    rerender(show(null, onClick));
    expect(document.activeElement).toBe(button);
    expect(button.hasAttribute('aria-disabled')).toBe(false);
    fireEvent.click(button);
    expect(onClick).toHaveBeenCalledTimes(1);
  });
});

it('the actions beside a field go to another line when the screen is narrow', () => {
  render(
    <MantineProvider>
      <FieldRowActions>
        <Button>Save</Button>
        <Button>Discard</Button>
      </FieldRowActions>
    </MantineProvider>,
  );

  expect(screen.getByRole('button', { name: 'Save' }).parentElement?.style.getPropertyValue('--group-wrap')).toBe('wrap');
});
