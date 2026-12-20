import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import type { JSX } from 'react';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { MantineProvider } from '@mantine/core';
import { FilterBar, type FilterSpec } from '@/shared/ui/FilterBar';
import { testTheme } from '@/test/render';

/**
 * `FilterBar` (directive №15 §2, Layer 3; `KIT.md` §6.3).
 *
 * ⛔ What is checked is what the component exists for: the user's choice lives IN
 * THE URL (`FR-14.29`), not in `useState`. So every assertion looks at
 * `location.search`, not at the field value: the field shows the right thing even when
 * nothing reached the URL (this is exactly what the `DocumentsPage` defect looked like,
 * UI audit lane 3 - the "Period" field took a value on screen, but no query
 * saw it).
 */

const states: FilterSpec = {
  id: 'state',
  label: 'Стан',
  options: [
    { value: 'Draft', label: 'Чернетка' },
    { value: 'Submitted', label: 'Подано' },
  ],
};

/** The URL as the router sees it right now. */
let search = '';

function Probe(): JSX.Element {
  search = useLocation().search;

  return <></>;
}

function show(node: JSX.Element, initial = '/admin/documents'): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[initial]}>
        {node}
        <Probe />
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  search = '';
});

describe('Значення фільтра живе в адресі (ФВ-14.29)', () => {
  it('введене в пошук ПОТРАПЛЯЄ в адресу', () => {
    show(<FilterBar search={{ label: 'Пошук' }} />);

    fireEvent.change(screen.getByLabelText('Пошук'), { target: { value: 'EQUIP' } });

    /*
     * ⛔ The main assertion of the file. Mutation proof: in `SearchField`
     * (`FilterBar.tsx`) replace `useUrlState(param)` with
     * `useState<string | null>(null)` - the field behaves on screen EXACTLY
     * the same (the value is typed, `getByDisplayValue` finds it), and
     * this line fails with `expected '' to be '?q=EQUIP'`.
     */
    expect(search).toBe('?q=EQUIP');
  });

  it('значення ЧИТАЄТЬСЯ з адреси при відкритті', () => {
    show(<FilterBar search={{ label: 'Пошук' }} />, '/admin/documents?q=EQUIP');

    // ⛔ This is exactly what "the screen can be sent to a colleague" means: the link
    // opens in the same view, instead of asking to choose again.
    expect(screen.getByLabelText('Пошук')).toHaveProperty('value', 'EQUIP');
  });

  it('обраний варіант переліку потрапляє в адресу СВОЇМ імʼям параметра', () => {
    show(<FilterBar filters={[states]} />);

    fireEvent.click(screen.getByLabelText('Стан'));
    fireEvent.click(screen.getByRole('option', { name: 'Чернетка' }));

    // ⛔ The URL gets the server VALUE (`Draft`), not the label ("Draft" label):
    // the label changes with the interface language, and a link sent to a colleague
    // would stop working for them in another language.
    expect(search).toBe('?state=Draft');
  });

  it('варіант переліку читається з адреси підписом, а не кодом', () => {
    show(<FilterBar filters={[states]} />, '/admin/documents?state=Submitted');

    expect(screen.getByLabelText('Стан')).toHaveProperty('value', 'Подано');
  });

  it('порожнє значення ПРИБИРАЄ параметр, а не лишає хвіст', () => {
    show(<FilterBar search={{ label: 'Пошук' }} />, '/admin/documents?q=EQUIP');

    fireEvent.change(screen.getByLabelText('Пошук'), { target: { value: '' } });

    expect(search).toBe('');
  });

  it('чужі параметри адреси не зачіпаються', () => {
    show(<FilterBar search={{ label: 'Пошук' }} />, '/admin/documents?panel=row-7');

    fireEvent.change(screen.getByLabelText('Пошук'), { target: { value: 'EQUIP' } });

    expect(search).toContain('panel=row-7');
    expect(search).toContain('q=EQUIP');
  });
});

describe('«Clear filters» зʼявляється сам — і лише коли є що чистити', () => {
  const clearLabel = 'Зняти фільтри';

  it('на чистій адресі кнопки НЕМАЄ', () => {
    show(<FilterBar search={{ label: 'Пошук' }} filters={[states]} clearLabel={clearLabel} />);

    /*
     * ⛔ Mutation proof: replace `hasValues` with `true` - the button appears
     * on an empty URL, and this line fails. A button that clears nothing is
     * the same dead-end element as "retry" on a permission denial.
     */
    expect(screen.queryByRole('button', { name: clearLabel })).toBeNull();
  });

  it('щойно в адресі зʼявляється значення — кнопка зʼявляється САМА', () => {
    show(<FilterBar search={{ label: 'Пошук' }} filters={[states]} clearLabel={clearLabel} />);

    fireEvent.change(screen.getByLabelText('Пошук'), { target: { value: 'EQUIP' } });

    // ⛔ Mutation proof in the other direction: make `hasValues` a constant `false` -
    // this line fails with "Unable to find an accessible element".
    expect(screen.getByRole('button', { name: clearLabel })).toBeDefined();
  });

  it('значення з адреси при відкритті так само показує кнопку', () => {
    show(
      <FilterBar search={{ label: 'Пошук' }} filters={[states]} clearLabel={clearLabel} />,
      '/admin/documents?state=Draft',
    );

    expect(screen.getByRole('button', { name: clearLabel })).toBeDefined();
  });

  it('кнопка чистить ОБИДВА параметри за ОДИН перехід і зникає', () => {
    show(
      <FilterBar search={{ label: 'Пошук' }} filters={[states]} clearLabel={clearLabel} />,
      '/admin/documents?q=EQUIP&state=Draft&panel=row-7',
    );

    fireEvent.click(screen.getByRole('button', { name: clearLabel }));

    /*
     * ⛔ Mutation proof: replace one `setParams({…})` call with two
     * sequential `useUrlState` setters in the same handler - both changes are
     * LOST (`useUrlState.ts`, UI audit lane 3), the URL stays
     * `?q=EQUIP&state=Draft&panel=row-7`, and this line fails.
     */
    expect(search).toBe('?panel=row-7');

    // ⚠ `?panel=` stays on purpose: the open drawer belongs to the SCREEN, not to
    // the filter row, and "Clear filters" closing it is not what
    // the user asked for.
    expect(screen.queryByRole('button', { name: clearLabel })).toBeNull();
  });
});

describe('onChange і D15-06', () => {
  it('onChange отримує значення З АДРЕСИ, включно з тими, що були при відкритті', () => {
    const changed = vi.fn();

    show(
      <FilterBar search={{ label: 'Пошук' }} filters={[states]} onChange={changed} />,
      '/admin/documents?state=Draft',
    );

    expect(changed).toHaveBeenLastCalledWith({ state: 'Draft' });

    fireEvent.change(screen.getByLabelText('Пошук'), { target: { value: 'EQ' } });

    expect(changed).toHaveBeenLastCalledWith({ state: 'Draft', q: 'EQ' });
  });

  it('onChange НЕ кличеться повторно, коли значення не змінилися', () => {
    const changed = vi.fn();

    show(<FilterBar search={{ label: 'Пошук' }} onChange={changed} />);

    const before = changed.mock.calls.length;

    fireEvent.change(screen.getByLabelText('Пошук'), { target: { value: '' } });

    // ⛔ Mutation proof: remove the signature string from the effect dependencies
    // (`[signature]` → no array) - the handler would be called on EVERY render,
    // and this number would grow.
    expect(changed.mock.calls.length).toBe(before);
  });

  it('порожній рядок фільтрів не малюється зовсім (D15-06)', () => {
    const { container } = render(
      <MantineProvider theme={testTheme}>
        <MemoryRouter>
          <FilterBar />
        </MemoryRouter>
      </MantineProvider>,
    );

    // An empty wrapper does not cost "nothing": it eats padding and breaks
    // the layout of the list page.
    expect(container.querySelector('[data-filter-bar]')).toBeNull();
  });
});

// ✎ DOCUX (UI review 27.11): an empty filter showed an empty field; in Documents - "All projects / All states".
describe('Порожній фільтр каже «All …»', () => {
  it('власна підказка сторінки — як є; без неї — загальне «All» з каталогу', () => {
    show(<FilterBar filters={[{ ...states, placeholder: 'Усі стани' }, { id: 'kind', label: 'Вид', options: [] }]} />);

    expect(screen.getByLabelText('Стан').getAttribute('placeholder')).toBe('Усі стани');
    expect(screen.getByLabelText('Вид').getAttribute('placeholder')).toBe('⟦filters.all⟧');
  });
});
