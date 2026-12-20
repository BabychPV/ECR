import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';
import { ConfirmModal } from '../ConfirmModal';
import { ReasonModal } from '../ReasonModal';

/**
 * P3-F2: focus after closing a modal is returned ONLY by `useRestoreFocus`; Mantine's own `returnFocus` is disabled
 * (`returnFocus={false}`), because it would later focus the menu button that has already disappeared / is still fading (a race).
 *
 * Mutation proof (manual, restored): remove `returnFocus={false}` from `ConfirmModal` or `ReasonModal` - the corresponding test
 * is red (the invoking button is focused twice: the hook and Mantine).
 */
function Host({ kind }: { readonly kind: 'confirm' | 'reason' }): JSX.Element {
  const [open, setOpen] = useState(false);

  return (
    <MantineProvider theme={testTheme}>
      <button type="button" onClick={() => setOpen(true)}>
        Trigger
      </button>
      {kind === 'confirm' ? (
        <ConfirmModal opened={open} title="Sure?" verb="Do" onConfirm={() => undefined} onClose={() => setOpen(false)} />
      ) : (
        <ReasonModal
          opened={open}
          title="Why?"
          label="Reason"
          confirmLabel="Go"
          onConfirm={() => undefined}
          onClose={() => setOpen(false)}
        />
      )}
    </MantineProvider>
  );
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe('модалки: фокус після закриття повертає лише наш хук', () => {
  for (const kind of ['confirm', 'reason'] as const) {
    it(`${kind}: Esc -> фокус на тригері, і тригер фокусується рівно один раз`, async () => {
      render(<Host kind={kind} />);
      const trigger = screen.getByRole('button', { name: 'Trigger' });
      trigger.focus();
      const original = HTMLElement.prototype.focus;
      const targets: Element[] = [];
      vi.spyOn(HTMLElement.prototype, 'focus').mockImplementation(function (this: HTMLElement, ...args) {
        targets.push(this);
        original.apply(this, args);
      });

      fireEvent.click(trigger);
      const dialog = await screen.findByRole('dialog');
      await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
      targets.length = 0;

      fireEvent.keyDown(dialog, { key: 'Escape' });
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await waitFor(() => expect(document.activeElement).toBe(trigger));
      // Give Mantine time for its own return (it runs after the transition finishes).
      await new Promise((resolve) => setTimeout(resolve, 300));

      expect(document.activeElement).toBe(trigger);
      expect(targets.filter((target) => target === trigger)).toHaveLength(1);
    });
  }
});
