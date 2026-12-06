import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Button, Menu, MantineProvider, MultiSelect, Popover, Select } from '@mantine/core';
import { theme } from '@/shared/theme/theme';

/**
 * Поведінка списків і меню з теми (`menuDefaults.ts`, P-1206-FULL-UI-PASS G3: A-09, C-06, C-07).
 *
 * ⛔ Компоненти тут — голі `Select`/`Menu`/`Popover` Mantine без жодного пропа поведінки: перевіряється саме
 * те, що дає ТЕМА. Мутація (локально): прибрати `...menuDefaults` з `theme.ts` — червоніють усі п'ять.
 */
afterEach(cleanup);

const Roles = [
  { value: 'Approver', label: 'Approver' },
  { value: 'Auditor', label: 'Auditor' },
  { value: 'DataEntry', label: 'Data entry' },
];

function RoleSelect({ onChange }: { onChange?: (value: string | null) => void }): JSX.Element {
  const [value, setValue] = useState<string | null>(null);

  return (
    <Select
      label="Role"
      searchable
      data={Roles}
      value={value}
      onChange={(next) => {
        setValue(next);
        onChange?.(next);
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

describe('Списки й меню: поведінка з теми', () => {
  it('C-06: прокрутка сторінки закриває відкритий список Select; прокрутка в самому списку — ні', async () => {
    show(<RoleSelect />);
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

  it('C-07: «фільтр + Enter» вибирає єдиний збіг', async () => {
    const onChange = vi.fn();
    show(<RoleSelect onChange={onChange} />);
    const user = userEvent.setup();

    const field = screen.getByRole('textbox', { name: 'Role' });
    await user.click(field);
    await user.type(field, 'Audit');
    await user.keyboard('{Enter}');

    expect(onChange).toHaveBeenLastCalledWith('Auditor');
    expect(field).toHaveProperty('value', 'Auditor');
  });

  it('C-07: Esc прибирає набраний текст, повертає обране значення й лишає фокус у полі', async () => {
    show(<RoleSelect />);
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
    expect(screen.queryByRole('listbox')).toBeNull();
  });

  it('C-07: у MultiSelect Esc теж чистить пошук, вибране лишається', async () => {
    show(<MultiSelect label="Roles" searchable data={Roles} defaultValue={['Approver']} />);
    const user = userEvent.setup();

    const field = screen.getByRole('textbox', { name: 'Roles' });
    await user.click(field);
    await user.type(field, 'zzz');
    await user.keyboard('{Escape}');

    expect(field).toHaveProperty('value', '');
    expect(document.activeElement).toBe(field);
    expect(screen.getAllByText('Approver').length).toBeGreaterThan(0);
  });
});
