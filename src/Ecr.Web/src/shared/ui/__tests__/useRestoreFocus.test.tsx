import { StrictMode, useState, type JSX } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, Menu } from '@mantine/core';
import { testTheme } from '@/test/render';
import { ConfirmModal } from '../ConfirmModal';
import { ReasonModal } from '../ReasonModal';

/**
 * PA-U-03: a modal mounted already open (`?dialog=`, lazy chunk), after Esc returns focus to
 * the trigger button, not to `BODY`.
 *
 * Mutation proof (manual, restored): remove `useRestoreFocus(opened)` from `ConfirmModal` - focus after
 * Esc stays on `BODY`, both tests are red.
 */
function Host({ mountOnly }: { readonly mountOnly: boolean }): JSX.Element {
  const [open, setOpen] = useState(false);

  return (
    <MantineProvider theme={testTheme}>
      <button type="button" onClick={() => setOpen(true)}>
        Trigger
      </button>
      {mountOnly ? (
        // As with `?dialog=`: the dialog exists in the tree only when open.
        open && <ConfirmModal opened title="Sure?" verb="Do" onConfirm={() => undefined} onClose={() => setOpen(false)} />
      ) : (
        <ConfirmModal opened={open} title="Sure?" verb="Do" onConfirm={() => undefined} onClose={() => setOpen(false)} />
      )}
    </MantineProvider>
  );
}

/**
 * P3-F2: the dialog is opened via a menu item («More» → «End this permit early…»): the item disappears together with the dropdown, so
 * the remembered element is no longer in the tree. Focus must return to the menu button, and without it to the heading, not to `BODY`.
 */
function MenuHost({
  mountOnly,
  hideTriggerOnOpen,
  closeDelayMs = 0,
}: {
  readonly mountOnly: boolean;
  readonly hideTriggerOnOpen: boolean;
  /**
   * How long until the menu list closes after clicking an item (in the browser - the `exit` transition). This is a simulated
   * delay, not a wait in the assert: all checks go through `waitFor`. Timing check 20.10: 20/20 in a row.
   */
  readonly closeDelayMs?: number;
}): JSX.Element {
  const [open, setOpen] = useState(false);
  const [triggerShown, setTriggerShown] = useState(true);
  const [menuOpened, setMenuOpened] = useState(false);
  const modal = (opened: boolean): JSX.Element => (
    <ReasonModal
      opened={opened}
      title="End early"
      label="Reason"
      confirmLabel="End"
      onConfirm={() => undefined}
      onClose={() => setOpen(false)}
    />
  );

  return (
    <MantineProvider theme={testTheme}>
      <h1>Permit page</h1>
      {/* The list closes AFTER the dialog opens (in the browser - Mantine's `exit` transition): the item is still in the tree when the hook remembers focus. */}
      <Menu opened={menuOpened} onChange={setMenuOpened} closeOnItemClick={false}>
        <Menu.Target>
          {triggerShown ? <button type="button">More</button> : <span />}
        </Menu.Target>
        <Menu.Dropdown>
          <Menu.Item
            onClick={() => {
              setOpen(true);
              setTimeout(() => {
                setMenuOpened(false);
                if (hideTriggerOnOpen) setTriggerShown(false);
              }, closeDelayMs);
            }}
          >
            End this permit early…
          </Menu.Item>
        </Menu.Dropdown>
      </Menu>
      {mountOnly ? open && modal(true) : modal(open)}
    </MantineProvider>
  );
}

afterEach(() => cleanup());

describe('useRestoreFocus: діалог відкрито пунктом меню', () => {
  for (const mountOnly of [true, false]) {
    it(`Esc повертає фокус на кнопку «More» (${mountOnly ? 'змонтовано відкритим' : 'opened перемикається'})`, async () => {
      render(<MenuHost mountOnly={mountOnly} hideTriggerOnOpen={false} />);
      const more = screen.getByRole('button', { name: 'More' });
      fireEvent.click(more);
      const item = await screen.findByRole('menuitem', { name: 'End this permit early…' });
      item.focus();
      fireEvent.click(item);
      const dialog = await screen.findByRole('dialog', { name: 'End early' });
      await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
      await waitFor(() => expect(document.querySelector('[role="menuitem"]')).toBeNull());

      fireEvent.keyDown(dialog, { key: 'Escape' });

      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'More' })));
    });
  }

  // The real race order (CI integ-y31): click on the item -> dialog opened -> Esc WHILE the item is still in the tree (the menu is fading)
  // -> the item unmounts. Focus should have stayed on «More», not gone with the item to BODY.
  for (const mountOnly of [true, false]) {
    it(`Esc до того, як меню розмонтувалось: фокус лишається на «More» (${mountOnly ? 'змонтовано відкритим' : 'opened перемикається'})`, async () => {
      render(<MenuHost mountOnly={mountOnly} hideTriggerOnOpen={false} closeDelayMs={400} />);
      fireEvent.click(screen.getByRole('button', { name: 'More' }));
      const item = await screen.findByRole('menuitem', { name: 'End this permit early…' });
      item.focus();
      fireEvent.click(item);
      const dialog = await screen.findByRole('dialog', { name: 'End early' });
      expect(document.querySelector('[role="menuitem"]')).not.toBeNull();

      fireEvent.keyDown(dialog, { key: 'Escape' });
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await waitFor(() => expect(document.querySelector('[role="menuitem"]')).toBeNull());

      expect(document.activeElement).toBe(screen.getByRole('button', { name: 'More' }));
    });
  }

  it('кнопки меню вже немає - фокус на заголовку сторінки, а не на BODY', async () => {
    render(<MenuHost mountOnly={false} hideTriggerOnOpen />);
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    const item = await screen.findByRole('menuitem', { name: 'End this permit early…' });
    item.focus();
    fireEvent.click(item);
    const dialog = await screen.findByRole('dialog', { name: 'End early' });
    await waitFor(() => expect(document.querySelector('[role="menuitem"]')).toBeNull());

    fireEvent.keyDown(dialog, { key: 'Escape' });

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('heading', { name: 'Permit page' })));
  });
});

describe('useRestoreFocus', () => {
  for (const [mountOnly, strict] of [
    [true, false],
    [false, false],
    [true, true], // dev mode: StrictMode mounts effects twice (this is how the e2e stand works)
  ] as const) {
    it(`Esc повертає фокус на кнопку-виклик (${mountOnly ? 'змонтовано відкритим' : 'opened перемикається'}${strict ? ', StrictMode' : ''})`, async () => {
      render(strict ? <StrictMode><Host mountOnly={mountOnly} /></StrictMode> : <Host mountOnly={mountOnly} />);
      const trigger = screen.getByRole('button', { name: 'Trigger' });
      trigger.focus();
      fireEvent.click(trigger);
      const dialog = await screen.findByRole('dialog', { name: 'Sure?' });
      await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));

      fireEvent.keyDown(dialog, { key: 'Escape' });

      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await waitFor(() => expect(document.activeElement).toBe(trigger));
    });
  }
});
