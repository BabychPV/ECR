import { useState, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { Drawer, MantineProvider, Menu } from '@mantine/core';
import { testTheme } from '@/test/render';
import { closeMenusOnEscape } from '../menuEscape';

/** F430: Esc with the focus on the button of an open menu. Without `closeMenusOnEscape` the first three cases are red. */
let remove: () => void = () => undefined;
beforeEach(() => {
  remove = closeMenusOnEscape();
});
afterEach(() => {
  cleanup();
  remove();
});

const Items = (
  <Menu.Dropdown>
    <Menu.Item>Delete</Menu.Item>
  </Menu.Dropdown>
);

function Own(): JSX.Element {
  return (
    <Menu>
      <Menu.Target>
        <button type="button">More</button>
      </Menu.Target>
      {Items}
    </Menu>
  );
}

function Held(): JSX.Element {
  const [opened, setOpened] = useState(false);

  return (
    <Menu opened={opened} onChange={setOpened}>
      <Menu.Target>
        <button type="button">More</button>
      </Menu.Target>
      {Items}
    </Menu>
  );
}

async function openAndEscape(): Promise<HTMLElement> {
  const button = screen.getByRole('button', { name: 'More' });
  fireEvent.click(button);
  await screen.findByRole('menu');
  button.focus();
  fireEvent.keyDown(button, { key: 'Escape' });

  return button;
}

describe('Esc on the button of an open menu', () => {
  it.each([['a menu on its own', <Own key="own" />], ['a menu whose state the screen holds', <Held key="held" />]])('closes %s and keeps the focus', async (_name, menu) => {
    render(<MantineProvider theme={testTheme}>{menu}</MantineProvider>);

    const button = await openAndEscape();

    await waitFor(() => expect(screen.queryByRole('menu')).toBeNull());
    expect(document.activeElement).toBe(button);
  });

  it('closes the menu and not the panel around it; the next Esc closes the panel', async () => {
    const onClose = vi.fn();
    render(
      <MantineProvider theme={testTheme}>
        <Drawer opened onClose={onClose}>
          <Own />
        </Drawer>
      </MantineProvider>,
    );

    const button = await openAndEscape();

    await waitFor(() => expect(screen.queryByRole('menu')).toBeNull());
    expect(onClose).not.toHaveBeenCalled();

    fireEvent.keyDown(button, { key: 'Escape' });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('does not touch a closed menu or another key', () => {
    render(<MantineProvider theme={testTheme}><Own /></MantineProvider>);
    const button = screen.getByRole('button', { name: 'More' });

    fireEvent.keyDown(button, { key: 'Escape' });
    expect(button.getAttribute('aria-expanded')).toBe('false');
    fireEvent.click(button);
    fireEvent.keyDown(button, { key: 'a' });
    expect(button.getAttribute('aria-expanded')).toBe('true');
  });
});
