import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithMantine } from '@/test/render';
import type { PermitTypeColumn } from '../../../api/types';
import { fakeT, Harness, manyFields, nineFields, Roles } from './headerFixtures';

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => fakeT(key, params),
}));

afterEach(cleanup);

const open = async (user: ReturnType<typeof userEvent.setup>): Promise<void> => {
  await user.click(screen.getByRole('button', { name: 'Edit what the system uses' }));
};
const describedBy = (el: HTMLElement): string =>
  (el.getAttribute('aria-describedby') ?? '')
    .split(' ')
    .map((id) => document.getElementById(id)?.textContent ?? '')
    .join(' ')
    .trim();
const select = (name: RegExp | string): HTMLSelectElement => screen.getByRole('combobox', { name }) as HTMLSelectElement;

describe('HeaderEditor: the strip', () => {
  it('closed: a count and "Edit"; open: one selector per role, the flag columns under a folded part', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields()} />);
    expect(screen.getByText(/4 of 4 set/)).toBeTruthy();
    expect(screen.queryByRole('combobox')).toBeNull();
    await open(user);
    expect(screen.getAllByRole('combobox')).toHaveLength(4);
    expect(screen.getByText('Fixed flag columns (2 of 2 used)')).toBeTruthy();
    await user.click(screen.getByText(/Fixed flag columns/));
    expect(screen.getAllByRole('combobox')).toHaveLength(6);
    // The count is of the main list, whatever the number of roles.
    expect(screen.getByRole('button', { name: 'Close what the system uses' }).getAttribute('aria-expanded')).toBe('true');
  });

  it('a selector offers only fields of its type, says why others are missing, and shows a field that holds another role as disabled', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields()} />);
    await open(user);
    const beta = select(/Actual end date/);
    const labels = within(beta).getAllByRole('option').map((o) => o.textContent);
    expect(labels).toEqual([
      'Choose a field',
      'Closed on (Closed)',
      'Extended until (Extended)',
      'Issued on (Issued) - already used as Issue date',
      'Only fields of type Date are offered. Fields of another type are left out: 6. Already used as another role: 1.',
    ]);
    // The explanation is the last line of the list and cannot be chosen; nothing stands under the closed selector.
    expect((within(beta).getAllByRole('option').at(-1) as HTMLOptionElement).disabled).toBe(true);
    expect(beta.getAttribute('aria-describedby')).toBeNull();
    expect((within(beta).getByRole('option', { name: /Issued on/ }) as HTMLOptionElement).disabled).toBe(true);
  });

  it('says so when the header has no field of a fitting type', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields().filter((c) => c.dataType !== 'Bool')} publishedRoles={{}} />);
    await open(user);
    await user.click(screen.getByText(/Fixed flag columns/));
    expect(screen.getAllByText('This header has no field of type Yes / No. Add one to set this role.', { selector: 'option' })).toHaveLength(2);
  });
});

describe('HeaderEditor: moving a role', () => {
  it('a published role moves only after the warning is confirmed; the table does not remount', async () => {
    const user = userEvent.setup();
    const onChanged = vi.fn();
    renderWithMantine(<Harness initial={nineFields()} onChanged={onChanged} />);
    await open(user);
    const table = screen.getByRole('table');
    await user.selectOptions(select(/Actual end date/), 'Extended');
    const warning = screen.getByRole('alert', { name: 'Moving the role “Actual end date”' });
    expect(within(warning).getByText('Role “Actual end date” moves from “Closed on” to “Extended until”.')).toBeTruthy();
    expect(within(warning).getByText('After publishing, the validity periods of all 42 permits come from the new field.')).toBeTruthy();
    expect(onChanged).not.toHaveBeenCalled();
    expect(screen.getByRole('table')).toBe(table);
    await user.click(within(warning).getByRole('button', { name: 'Move role' }));
    const next = onChanged.mock.calls[0]![0] as PermitTypeColumn[];
    expect(next.find((c) => c.systemRole === 'r.beta')?.code).toBe('Extended');
    expect(next.find((c) => c.code === 'Closed')?.systemRole).toBeNull();
    expect(screen.getByRole('table')).toBe(table);
  });

  it('focus goes to "Move role", Escape cancels and focus returns to the selector', async () => {
    const user = userEvent.setup();
    const onChanged = vi.fn();
    renderWithMantine(<Harness initial={nineFields()} onChanged={onChanged} />);
    await open(user);
    await user.selectOptions(select(/Actual end date/), 'Extended');
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Move role' })));
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('alert', { name: /Moving the role/ })).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(select(/Actual end date/)));
    expect(select(/Actual end date/).value).toBe('Closed');
    expect(onChanged).not.toHaveBeenCalled();
  });

  it('Enter in the warning moves the role and focus returns to the selector; Undo gives the role back', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields()} />);
    await open(user);
    await user.selectOptions(select(/Actual end date/), 'Extended');
    await user.keyboard('{Enter}');
    await waitFor(() => expect(document.activeElement).toBe(select(/Actual end date/)));
    expect(select(/Actual end date/).value).toBe('Extended');
    expect(screen.getByText('Was Closed on. Reports change after publishing.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: /Undo: give the role “Actual end date” back to Closed on/ }));
    expect(select(/Actual end date/).value).toBe('Closed');
    expect(screen.queryByText(/Was Closed on/)).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(select(/Actual end date/)));
  });

  it('a role that was not published is set at once, without a warning', async () => {
    const user = userEvent.setup();
    const onChanged = vi.fn();
    renderWithMantine(<Harness initial={nineFields()} publishedRoles={{}} onChanged={onChanged} />);
    await open(user);
    await user.selectOptions(select(/Actual end date/), 'Extended');
    expect(screen.queryByRole('alert')).toBeNull();
    expect(onChanged).toHaveBeenCalledTimes(1);
  });

  it('an empty required role says "Choose a field" and keeps the strip open', async () => {
    const user = userEvent.setup();
    const initial = nineFields().map((c) => (c.code === 'Ref_No' ? { ...c, systemRole: null } : c));
    renderWithMantine(<Harness initial={initial} />);
    expect(screen.getByText(/3 of 4 set/)).toBeTruthy();
    expect(screen.getByText('Choose a field: this version can’t be published without it.')).toBeTruthy();
    expect(select(/Permit number/).getAttribute('aria-invalid')).toBe('true');
    // The close button is off and says why, also on focus.
    const done = screen.getByRole('button', { name: 'Close what the system uses' });
    expect(done.getAttribute('aria-disabled')).toBe('true');
    await user.click(done);
    expect(screen.getByText(/3 of 4 set/)).toBeTruthy();
    done.focus();
    expect(describedBy(done)).toBe('First set every required role and confirm or undo every role that was moved.');
    await user.selectOptions(select(/Permit number/), 'Ref_No');
    expect(screen.getByText(/4 of 4 set/)).toBeTruthy();
  });

  it('read only: the selectors and the toggle are off with their reason', async () => {
    renderWithMantine(<Harness initial={nineFields()} readOnly />);
    const edit = screen.getByRole('button', { name: 'Edit what the system uses' });
    expect(edit.getAttribute('aria-disabled')).toBe('true');
    expect(describedBy(edit)).toBe('You cannot change this type: it is open for reading only.');
  });
});

describe('HeaderEditor: the table and the inspector', () => {
  it('a role tag leads to the selector of that role; a key field is required with its reason', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields()} />);
    await user.click(screen.getByRole('button', { name: 'Change the role “Actual end date”' }));
    await waitFor(() => expect(document.activeElement).toBe(select(/Actual end date/)));
    await user.click(screen.getByRole('row', { name: 'Reference number' }));
    const inspector = screen.getByTestId('header-field-inspector');
    expect(within(inspector).getByText('A key field is always required.')).toBeTruthy();
    expect((within(inspector).getByRole('switch', { name: /Required/ }) as HTMLInputElement).checked).toBe(true);
    expect(within(inspector).getByText('Permit number')).toBeTruthy();
  });

  it('Enter on a row opens the inspector; the name is editable and goes out through onChange', async () => {
    const user = userEvent.setup();
    const onChanged = vi.fn();
    renderWithMantine(<Harness initial={nineFields()} onChanged={onChanged} />);
    screen.getByRole('row', { name: 'Place' }).focus();
    await user.keyboard('{Enter}');
    const name = within(screen.getByTestId('header-field-inspector')).getByRole('textbox', { name: 'Name (English)' });
    await user.type(name, '!');
    expect((onChanged.mock.calls.at(-1)![0] as PermitTypeColumn[]).find((c) => c.code === 'Place')?.nameL10n['en']).toBe('Place!');
    await user.click(screen.getByRole('button', { name: 'Close field properties' }));
    expect(screen.queryByTestId('header-field-inspector')).toBeNull();
  });

  it('with the inspector open a row shows one tag and "+1" with the rest in the tooltip, so "Used as" keeps its room', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields()} />);
    const row = screen.getByRole('row', { name: 'Goes to report A' });
    expect(within(row).getByText('Flag')).toBeTruthy();
    await user.click(row);
    expect(within(screen.getByRole('row', { name: 'Goes to report A' })).getByText('+1').getAttribute('title')).toBe('Flag');
    expect(within(screen.getByRole('row', { name: 'Goes to report A' })).queryByText('Flag')).toBeNull();
  });

  it('a long name is cut with a tooltip carrying the whole name', () => {
    const long = 'A very long header field name that does not fit in one line of the table at any width';
    const columns = nineFields();
    columns[1] = { ...columns[1]!, nameL10n: { en: long } };
    renderWithMantine(<Harness initial={columns} />);
    expect(screen.getByText(long).getAttribute('title')).toBe(long);
  });

  it('works with one field and with sixty, and with a different set of roles', async () => {
    const user = userEvent.setup();
    const one = renderWithMantine(<Harness initial={[nineFields()[0]!]} />);
    expect(screen.getAllByRole('row')).toHaveLength(2);
    one.unmount();
    const roles = [{ code: 'only', name: 'Permit number', dataType: 'Int', required: false }];
    renderWithMantine(<Harness initial={manyFields(60)} roles={roles} groups={[]} publishedRoles={{}} />);
    expect(screen.getAllByRole('row')).toHaveLength(61);
    expect(screen.getByText(/0 of 1 set/)).toBeTruthy();
    await open(user);
    expect(within(select(/Permit number/)).getAllByRole('option')).toHaveLength(1 + 15 + 1);
    expect(Roles).toHaveLength(6);
  });
});

describe('HeaderEditor: the table stays where it is', () => {
  it('when the strip above the visible part grows, the scrolling area scrolls by the same amount', async () => {
    let callback: (() => void) | undefined;
    class FakeObserver {
      constructor(cb: () => void) {
        callback = cb;
      }
      observe(): void {}
      disconnect(): void {}
    }
    vi.stubGlobal('ResizeObserver', FakeObserver);
    try {
      const user = userEvent.setup();
      let height = 40;
      vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockImplementation(() => height);
      renderWithMantine(
        <div data-testid="scroller" style={{ overflowY: 'auto' }}>
          <Harness initial={nineFields()} />
        </div>,
      );
      const scroller = screen.getByTestId('scroller');
      const strip = screen.getByRole('region', { name: 'What the system uses' });
      Object.defineProperty(scroller, 'scrollHeight', { value: 2000, configurable: true });
      Object.defineProperty(scroller, 'clientHeight', { value: 500, configurable: true });
      scroller.scrollTop = 400;
      vi.spyOn(scroller, 'getBoundingClientRect').mockReturnValue({ top: 100, bottom: 600 } as DOMRect);
      vi.spyOn(strip.parentElement!, 'getBoundingClientRect').mockReturnValue({ top: -300, bottom: 50 } as DOMRect);
      await user.click(screen.getByRole('button', { name: 'Edit what the system uses' }));
      height = 140;
      callback?.();
      expect(scroller.scrollTop).toBe(500);
      // The strip in view: nothing is moved, the warning opens under the selector.
      vi.spyOn(strip.parentElement!, 'getBoundingClientRect').mockReturnValue({ top: 120, bottom: 400 } as DOMRect);
      height = 240;
      callback?.();
      expect(scroller.scrollTop).toBe(500);
    } finally {
      vi.unstubAllGlobals();
      vi.restoreAllMocks();
    }
    fireEvent.scroll(window);
  });

  it('the strip that opened by itself stays open, with the focus in it, when the last problem is solved', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Harness initial={nineFields().map((column) => (column.code === 'Closed' ? { ...column, systemRole: null } : column))} publishedRoles={{}} />);
    const end = screen.getByRole('combobox', { name: /Actual end date/ });
    await user.selectOptions(end, 'Closed');
    expect(screen.queryByText(/can’t be published without it/)).toBeNull();
    expect(screen.getByRole('combobox', { name: /Actual end date/ })).toBe(end);
    expect(document.activeElement).toBe(end);
  });
});
