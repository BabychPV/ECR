import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { Button, MantineProvider, Menu, Popover } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { limitToRoom } from '@/shared/theme/popoverRoom';

/**
 * F323: the height of a dropdown is limited by the free place beside its button. jsdom has no layout, so the sizes are given here; in a real
 * browser - `e2e/helpFitsWindow.spec.ts`.
 */
afterEach(() => {
  cleanup();
  document.body.innerHTML = '';
  vi.restoreAllMocks();
});

/** A dropdown whose content is `whole` px high; limited, it is as high as the place. */
function parts(whole: number, role = 'dialog'): { button: HTMLButtonElement; dropdown: HTMLDivElement } {
  const button = document.createElement('button');
  const dropdown = document.createElement('div');
  dropdown.setAttribute('role', role);
  dropdown.tabIndex = -1;
  document.body.append(button, dropdown);
  const height = (): number =>
    dropdown.hasAttribute('data-ecr-tall') ? Math.min(whole, Number.parseInt(dropdown.style.getPropertyValue('--ecr-room'), 10)) : whole;
  Object.defineProperties(dropdown, {
    offsetHeight: { get: height },
    clientHeight: { get: () => height() - 2 },
    scrollHeight: { get: () => whole - 2 },
  });

  return { button, dropdown };
}

describe('limitToRoom', () => {
  it('a dropdown that fits is left alone', () => {
    const { button, dropdown } = parts(300);
    button.focus();
    limitToRoom(dropdown, button, 300);

    expect(dropdown.hasAttribute('data-ecr-tall')).toBe(false);
    expect(document.activeElement).toBe(button);
    expect(dropdown.tabIndex).toBe(-1);
  });

  it('a taller one is limited to the place and takes the focus from its button', () => {
    const { button, dropdown } = parts(1900);
    button.focus();
    limitToRoom(dropdown, button, 590.7);

    expect(dropdown.hasAttribute('data-ecr-tall')).toBe(true);
    expect(dropdown.style.getPropertyValue('--ecr-room')).toBe('590px');
    expect(dropdown.tabIndex).toBe(0);
    expect(document.activeElement).toBe(dropdown);

    fireEvent.keyDown(dropdown, { key: 'Escape' });
    expect(document.activeElement).toBe(button);
  });

  it('it stays limited at the next measurement, and is free again when the window grows', () => {
    const { button, dropdown } = parts(700);
    limitToRoom(dropdown, button, 500);
    limitToRoom(dropdown, button, 600);
    expect(dropdown.style.getPropertyValue('--ecr-room')).toBe('600px');
    expect(dropdown.hasAttribute('data-ecr-tall')).toBe(true);

    limitToRoom(dropdown, button, 700);
    expect(dropdown.hasAttribute('data-ecr-tall')).toBe(false);
    expect(dropdown.tabIndex).toBe(-1);
  });

  it('the focus of somebody else, a menu and a tooltip are not touched', () => {
    const other = document.createElement('input');
    const dialog = parts(1900);
    document.body.append(other);
    other.focus();
    limitToRoom(dialog.dropdown, dialog.button, 500);
    expect(document.activeElement).toBe(other);

    const menu = parts(1900, 'menu');
    menu.button.focus();
    limitToRoom(menu.dropdown, menu.button, 500);
    expect(menu.dropdown.hasAttribute('data-ecr-tall')).toBe(true);
    expect(document.activeElement).toBe(menu.button);
    expect(menu.dropdown.tabIndex).toBe(-1);
  });
});

describe('the theme limits every dropdown', () => {
  it.each(['Popover', 'Menu'] as const)('%s', async (kind) => {
    // In jsdom the place is 0 px, so the least one counts; the dropdown is 5,000 px high.
    vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockReturnValue(5_000);
    render(
      <MantineProvider theme={theme}>
        {kind === 'Popover' ? (
          <Popover>
            <Popover.Target><Button>Open</Button></Popover.Target>
            <Popover.Dropdown data-testid="dropdown">Lines</Popover.Dropdown>
          </Popover>
        ) : (
          <Menu>
            <Menu.Target><Button>Open</Button></Menu.Target>
            <Menu.Dropdown data-testid="dropdown"><Menu.Item>Line</Menu.Item></Menu.Dropdown>
          </Menu>
        )}
      </MantineProvider>,
    );
    fireEvent.click(screen.getByRole('button', { name: 'Open' }));

    await waitFor(() => expect(screen.getByTestId('dropdown').hasAttribute('data-ecr-tall')).toBe(true));
  });
});
