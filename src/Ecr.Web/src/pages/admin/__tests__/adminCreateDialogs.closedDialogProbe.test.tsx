import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { TemplatesPage } from '@/pages/admin/TemplatesPage';
import { UnitsPage } from '@/pages/admin/UnitsPage';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149, group «reset after success → button disabled»: create dialogs on the administration pages
 * («New unit», «New template», «New methodology») that have closed (still in the DOM) or are still waiting for the list
 * to reload do not create a second time.
 *
 * The probe is at the level of the REAL page (the owner), the write is held by the test, the list reload is the reads gate:
 * - UnitsPage «New unit» - window 2: `await invalidateQueries(units)`; `if (create.isPending) return` in
 *   the handler (the `usePendingLoading` spinner has not turned on yet). Window 3: code/symbol/name/dimension reset →
 *   `disabled`. CLOSED, one `POST /units`.
 * - TemplatesPage «New template» - window 2: `loading={create.isPending}` (disabled); window 3: code and name
 *   reset → `disabled`. CLOSED, one `POST /templates`.
 * - MethodologiesPage «New methodology» - like «New unit»: `isPending` in the handler, then `disabled`. CLOSED,
 *   one `POST /methodologies`.
 *
 * F13 (base 0c1ec8ad9): «filled, closed WITHOUT saving (Escape)» was OPEN on all three - the dialogs are always
 * mounted, «Cancel» does not reset the form, the button of the closed `Modal` sent a `POST`. The guard is in the handlers (`!creating ||`); without
 * it - the corresponding test of the second suite is red.
 */

function me(permissions: string[]): unknown {
  return {
    userId: 1,
    userName: 'tester',
    language: 'en',
    permissions,
    isSimulation: false,
    denies: [],
    grants: {},
    mustChangePassword: false,
    simulatedForUserId: null,
  };
}

const isOpen = (): boolean => screen.queryByRole('dialog') !== null;

const units = [
  { id: 1, code: 'kg', dimensionId: 1, factorToBase: '1.0000000000', offsetToBase: '0.0000000000', dimensionCode: 'Mass' },
];

interface Dialog {
  readonly name: string;
  readonly read: (url: string) => unknown;
  readonly reply: unknown;
  readonly post: string;
  /** Render the page, open the dialog and fill it in: returns the save button. */
  readonly open: () => Promise<HTMLElement>;
}

const Dialogs: readonly Dialog[] = [
  {
    name: 'UnitsPage «New unit»',
    read: (url) => (url.endsWith('/api/v1/me') ? me(['Uom.EditCatalog']) : url.endsWith('/api/v1/units') ? units : {}),
    reply: { ...units[0], id: 3, code: 'g' },
    post: '/api/v1/units',
    open: async () => {
      renderKeepMounted(<UnitsPage />);
      fireEvent.click(await screen.findByRole('button', { name: '⟦units.new⟧' }));
      const dialog = await screen.findByRole('dialog');
      fireEvent.change(within(dialog).getByLabelText('⟦units.newCode⟧'), { target: { value: 'g' } });
      fireEvent.change(within(dialog).getByLabelText('⟦units.symbol⟧'), { target: { value: 'g' } });
      fireEvent.change(within(dialog).getByLabelText('⟦units.name⟧'), { target: { value: 'Gram' } });
      fireEvent.click(within(dialog).getByRole('textbox', { name: '⟦units.dimension⟧' }));
      fireEvent.click(await screen.findByRole('option', { name: /Mass/ }));
      const save = within(dialog).getByRole('button', { name: '⟦units.new⟧' });
      await waitFor(() => {
        expect(save).toHaveProperty('disabled', false);
      });

      return save;
    },
  },
  {
    name: 'TemplatesPage «New template»',
    read: (url) =>
      url.endsWith('/api/v1/me')
        ? me(['Template.Edit', 'Template.View'])
        : url.endsWith('/api/v1/templates')
          ? { items: [], nextCursor: null, totalCount: 0 }
          : url.endsWith('/api/v1/languages')
            ? [{ code: 'en', nameNative: 'English', isDefault: true, isActive: true }]
            : [],
    reply: { templateId: 5 },
    post: '/api/v1/templates',
    open: async () => {
      renderKeepMounted(<TemplatesPage />);
      fireEvent.click((await screen.findAllByRole('button', { name: '⟦templates.create⟧' }))[0] as HTMLElement);
      const dialog = await screen.findByRole('dialog');
      fireEvent.change(within(dialog).getByLabelText('⟦templates.code⟧'), { target: { value: 'AIR' } });
      fireEvent.change(await within(dialog).findByLabelText(/templates\.name/), { target: { value: 'Air' } });
      const save = within(dialog).getByRole('button', { name: '⟦common.save⟧' });
      await waitFor(() => {
        expect(save).toHaveProperty('disabled', false);
      });

      return save;
    },
  },
  {
    name: 'MethodologiesPage «New methodology»',
    read: (url) => (url.endsWith('/api/v1/me') ? me(['Calculation.EditFormula', 'Calculation.View']) : url.endsWith('/api/v1/methodologies') ? [] : {}),
    reply: { methodologyId: 4 },
    post: '/api/v1/methodologies',
    open: async () => {
      renderKeepMounted(<MethodologiesPage />);
      fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.newMethodology⟧' }));
      const dialog = await screen.findByRole('dialog');
      fireEvent.change(within(dialog).getByLabelText('⟦methodologies.code⟧'), { target: { value: 'M-AIR' } });
      fireEvent.change(within(dialog).getByLabelText('⟦methodologies.name⟧'), { target: { value: 'Air' } });
      const save = within(dialog).getByRole('button', { name: '⟦methodologies.create⟧' });
      await waitFor(() => {
        expect(save).toHaveProperty('disabled', false);
      });

      return save;
    },
  },
];

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: діалоги створення на сторінках адміністрування — один запит на відкриття', () => {
  it.each(Dialogs)('$name: один POST у всіх трьох вікнах', async (probe) => {
    const server = holdWrites({ read: probe.read, write: () => ({ body: probe.reply }) });
    const gate = gateReads();
    const save = await probe.open();

    await probeThreeWindows({
      server,
      gate,
      button: () => save,
      isOpen,
      expected: [`POST ${probe.post}`],
      awaitedRead: probe.post,
    });
  });

  it.each(Dialogs)('$name: заповнено, закрито без запису — кнопка закритого вікна нічого не шле', async (probe) => {
    const server = holdWrites({ read: probe.read, write: () => ({ body: probe.reply }) });
    const save = await probe.open();

    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });

    // ✎ G1 (tester 06.12): Esc with input asks «Discard unsaved changes?» - here the answer is «Discard».

    discardIfAsked();
    await waitFor(() => {
      expect(isOpen()).toBe(false);
    });
    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual([]);
  });
});

/** Dialog shell (`dialogGuard.tsx`): after Esc with input - a question; «Discard» closes the window. */
function discardIfAsked(): void {
  const discard = screen.queryByTestId('dialog-discard-confirm');
  if (discard !== null) fireEvent.click(discard);
}
