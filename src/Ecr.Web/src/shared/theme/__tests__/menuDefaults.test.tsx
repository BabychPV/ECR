import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Button, Menu, MantineProvider, Popover, Select } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { useSearchSelect } from '@/shared/theme/menuDefaults';

/**
 * Lists and menus (`menuDefaults.ts`, P-1206-FULL-UI-PASS G3: A-09, C-06, C-07).
 *
 * ⛔ Closing on scroll is checked on bare Mantine `Select`/`Menu`/`Popover`: this is provided by the THEME (mutation locally:
 * remove `...menuDefaults` from `theme.ts` and the first two cases go red). Enter/Esc only with the screen's consent
 * (`useSearchSelect`): the theme does not have them, and a list filtered by the server is not spoiled by Enter (card review 07.12).
 */
afterEach(cleanup);

const Roles = [
  { value: 'Approver', label: 'Approver' },
  { value: 'Auditor', label: 'Auditor' },
  { value: 'DataEntry', label: 'Data entry' },
];

/** Role Select of a screen that opted into `useSearchSelect` (like `GroupAssignmentsPanel`). */
function RoleSelect({ onChange, onBlur }: { onChange?: (value: string | null) => void; onBlur?: () => void }): JSX.Element {
  const [value, setValue] = useState<string | null>(null);
  const search = useSearchSelect(Roles, value);

  return (
    <Select
      label="Role"
      data={Roles}
      value={value}
      onBlur={onBlur}
      onChange={(next) => {
        setValue(next);
        onChange?.(next);
      }}
      {...search}
    />
  );
}

/** A list filtered by the server with a delay (reference cell, `ColumnDefPicker`) without `useSearchSelect`. */
function ServerFiltered({ onChange }: { onChange: (value: string | null) => void }): JSX.Element {
  const [value, setValue] = useState<string | null>('B');
  const [search, setSearch] = useState('Beta');
  // The server response to what was typed has not arrived yet: the list shows the previous, unfiltered list.
  const data = [
    { value: 'A', label: 'Alpha' },
    { value: 'B', label: 'Beta' },
  ];

  return (
    <Select
      label="Lookup"
      searchable
      filter={({ options }) => options}
      data={data}
      value={value}
      searchValue={search}
      onSearchChange={setSearch}
      onChange={(next) => {
        setValue(next);
        onChange(next);
      }}
    />
  );
}

function show(node: JSX.Element): void {
  render(
    <MantineProvider theme={theme}>
      <p data-testid="page">page</p>
      {node}
    </MantineProvider>,
  );
}

describe('Списки й меню', () => {
  it('C-06: прокрутка сторінки закриває відкритий список Select; прокрутка в самому списку — ні', async () => {
    show(<Select label="Role" searchable data={Roles} />);
    const user = userEvent.setup();

    await user.click(screen.getByRole('textbox', { name: 'Role' }));
    const list = await screen.findByRole('listbox');

    fireEvent.wheel(screen.getByRole('option', { name: 'Auditor' }));
    expect(screen.getByRole('listbox')).toBe(list);

    fireEvent.wheel(screen.getByTestId('page'));
    await waitFor(() => expect(screen.queryByRole('listbox')).toBeNull());
  });

  it('A-09: прокрутка сторінки закриває меню (More) і поповер', async () => {
    show(
      <>
        <Menu>
          <Menu.Target>
            <Button>More</Button>
          </Menu.Target>
          <Menu.Dropdown>
            <Menu.Item>Delete</Menu.Item>
          </Menu.Dropdown>
        </Menu>
        <Popover>
          <Popover.Target>
            <Button>Choose a period</Button>
          </Popover.Target>
          <Popover.Dropdown>
            <p>months</p>
          </Popover.Dropdown>
        </Popover>
      </>,
    );
    const user = userEvent.setup();

    await user.click(screen.getByRole('button', { name: 'More' }));
    expect(await screen.findByRole('menu')).toBeDefined();
    fireEvent.wheel(screen.getByTestId('page'));
    await waitFor(() => expect(screen.queryByRole('menu')).toBeNull());

    await user.click(screen.getByRole('button', { name: 'Choose a period' }));
    expect(await screen.findByText('months')).toBeDefined();
    fireEvent.wheel(screen.getByText('months'));
    expect(screen.getByText('months')).toBeDefined();
    fireEvent.wheel(screen.getByTestId('page'));
    await waitFor(() => expect(screen.queryByText('months')).toBeNull());
  });

  it('C-07 (useSearchSelect): «фільтр + Enter» вибирає єдиний збіг; Enter на чинному значенні його не знімає', async () => {
    const onChange = vi.fn();
    show(<RoleSelect onChange={onChange} />);
    const user = userEvent.setup();

    const field = screen.getByRole('textbox', { name: 'Role' });
    await user.click(field);
    await user.type(field, 'Audit');
    await user.keyboard('{Enter}');
    expect(onChange).toHaveBeenLastCalledWith('Auditor');
    expect(field).toHaveProperty('value', 'Auditor');

    await user.click(field);
    await user.keyboard('{Enter}');
    expect(field).toHaveProperty('value', 'Auditor');
    expect(onChange).not.toHaveBeenCalledWith(null);
  });

  it('C-07 (useSearchSelect): Esc повертає пошук до обраного, фокус лишається, onBlur не викликається', async () => {
    const onBlur = vi.fn();
    show(<RoleSelect onBlur={onBlur} />);
    const user = userEvent.setup();

    const field = screen.getByRole('textbox', { name: 'Role' });
    await user.click(field);
    await user.type(field, 'Data');
    await user.keyboard('{Enter}');
    expect(field).toHaveProperty('value', 'Data entry');

    await user.clear(field);
    await user.type(field, 'zzz');
    await user.keyboard('{Escape}');

    expect(field).toHaveProperty('value', 'Data entry');
    expect(document.activeElement).toBe(field);
    expect(onBlur).not.toHaveBeenCalled();
  });

  // ⚠ Clearing the current value with Enter (active option = selected, `allowDeselect`) is standard Mantine behaviour, also on main;
  // the theme does not change it. Here: that the theme does not add "first row of a stale list" (mutation: `selectFirstOptionOnChange`
  // in the theme selects "Alpha", red).
  it('огляд 07.12: список, що фільтрує сервер, з обраним значенням — Enter не бере застарілий перший рядок', async () => {
    const onChange = vi.fn();
    show(<ServerFiltered onChange={onChange} />);
    const user = userEvent.setup();

    const field = screen.getByRole('textbox', { name: 'Lookup' });
    await user.click(field);
    // Part of the current label + Enter before the server response (the first row of the old list is "Alpha").
    await user.clear(field);
    await user.type(field, 'Be');
    await user.keyboard('{Enter}');

    expect(onChange).not.toHaveBeenCalledWith('A');
    expect(field).not.toHaveProperty('value', 'Alpha');
  });
});
