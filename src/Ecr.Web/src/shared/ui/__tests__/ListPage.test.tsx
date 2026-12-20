import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { ListPage, type ListPageProps } from '@/shared/ui/ListPage';
import type { StatStripItems } from '@/shared/ui/StatStrip';

/**
 * `UI-06`, layer 3: list page template
 * (`PageHeader + StatStrip? + FilterBar + DataTable + DetailDrawer`).
 *
 * ⚠ `FilterBar` and `DataTable` do NOT come here - they are written by a parallel branch, and
 * the template takes these parts as nodes (`filters`, `table`). So in the tests plain nodes stand
 * in their places: the COMPOSITION is checked, not someone else's
 * implementation.
 */

const stats: StatStripItems = [
  { id: 'running', label: 'running', value: 3 },
  { id: 'failed', label: 'failed today', value: 7, tone: 'danger' },
];

function show(props: ListPageProps, url = '/admin/jobs'): HTMLElement {
  const { container } = render(
    <MantineProvider theme={theme}>
      <MemoryRouter initialEntries={[url]}>
        <div data-probe="">
          <ListPage {...props} />
        </div>
      </MemoryRouter>
    </MantineProvider>,
  );

  const probe = container.querySelector<HTMLElement>('[data-probe]');
  if (probe === null) throw new Error('пробний вузол не змонтувався');

  return probe;
}

function table(text = 'Jobs table'): ReactNode {
  return <div data-testid="table">{text}</div>;
}

function detail(): ListPageProps['detail'] {
  return {
    panelId: 'J-10427',
    title: 'J-10427',
    closeLabel: 'Close details',
    children: <p data-testid="panel-body">Started by D. Akhmetova</p>,
  };
}

afterEach(cleanup);

describe('ListPage збирає шаблон у заданому порядку', () => {
  it('шапка → смуга → фільтри → таблиця', () => {
    const container = show({
      header: { title: 'Jobs' },
      stats: { label: 'Summary', items: stats },
      filters: <div data-testid="filters">filters</div>,
      table: table(),
    });

    const order = [...container.querySelectorAll('[data-list-page] > *')].map((node) => {
      if (node.hasAttribute('data-stat-strip')) return 'stats';
      if (node.hasAttribute('data-list-filters')) return 'filters';
      if (node.hasAttribute('data-list-table')) return 'table';

      return 'header';
    });

    expect(order).toEqual(['header', 'stats', 'filters', 'table']);
  });

  it('заголовок малює PageHeader — один h-рівень, не власний', () => {
    show({ header: { title: 'Jobs' }, table: table() });

    expect(screen.getByRole('heading', { name: 'Jobs' })).toBeDefined();
  });

  it('власного <main> шаблон НЕ малює: його дає AppLayout', () => {
    const container = show({ header: { title: 'Jobs' }, table: table() });

    // A second `main` on the page is a violation of `landmark-no-duplicate-main`.
    expect(container.querySelector('main')).toBeNull();
  });

  it('вміст переліку доходить як є', () => {
    show({ header: { title: 'Jobs' }, table: table('Nothing to show') });

    expect(screen.getByTestId('table').textContent).toBe('Nothing to show');
  });
});

describe('D15-06: елемент без даних не малюється', () => {
  it('немає показників — немає смуги', () => {
    const container = show({ header: { title: 'Jobs' }, table: table() });

    expect(container.querySelector('[data-stat-strip]')).toBeNull();
    expect(screen.queryByRole('group')).toBeNull();
  });

  it('є показники — смуга є (перевірка не ловить усе підряд)', () => {
    const container = show({
      header: { title: 'Jobs' },
      stats: { label: 'Summary', items: stats },
      table: table(),
    });

    expect(container.querySelector('[data-stat-strip]')).not.toBeNull();
    expect(screen.getByRole('group', { name: 'Summary' })).toBeDefined();
  });

  it('порожній перелік показників (повз типи) теж не малює смуги', () => {
    const container = show({
      header: { title: 'Jobs' },
      stats: { label: 'Summary', items: [] as unknown as StatStripItems },
      table: table(),
    });

    expect(container.querySelector('[data-stat-strip]')).toBeNull();
  });

  it('немає фільтрів — немає й порожнього рядка над таблицею', () => {
    const container = show({ header: { title: 'Jobs' }, table: table() });

    expect(container.querySelector('[data-list-filters]')).toBeNull();
  });

  it.each([null, false, undefined, ''])('порожній вузол фільтрів виду %o не малюється', (node) => {
    const container = show({
      header: { title: 'Jobs' },
      filters: node as ReactNode,
      table: table(),
    });

    expect(container.querySelector('[data-list-filters]')).toBeNull();
  });

  it('немає підвалу — немає обгортки під таблицею', () => {
    const container = show({ header: { title: 'Jobs' }, table: table() });

    expect(container.querySelector('[data-list-footer]')).toBeNull();
  });
});

describe('L2: шухляда подробиць закрита за замовчуванням', () => {
  /*
   * ⛔ The directive rule (§0, `L2`) is formulated exactly as a check:
   * "after render `queryByRole('complementary')` = null". That alone
   * is not enough - `complementary` does not appear even when the drawer is open
   * (Mantine declares it as `role="dialog"`, as directly stated in
   * `DetailDrawer.tsx`). So the CONTENT is also checked: there are no details
   * on screen at all.
   */
  it('після рендера немає ні complementary, ні dialog, ні вмісту шухляди', () => {
    show({ header: { title: 'Jobs' }, table: table(), detail: detail() });

    expect(screen.queryByRole('complementary')).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByTestId('panel-body')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Close details' })).toBeNull();
  });

  it('?panel= з ЧУЖИМ ключем шухляду не відкриває', () => {
    show({ header: { title: 'Jobs' }, table: table(), detail: detail() }, '/admin/jobs?panel=J-1');

    expect(screen.queryByTestId('panel-body')).toBeNull();
  });

  /*
   * ⚠ A mirror: without this test the previous two would be green even when the
   * drawer is not connected to the template at all.
   */
  it('?panel= зі СВОЇМ ключем відкриває — шухляда справді в шаблоні', () => {
    show(
      { header: { title: 'Jobs' }, table: table(), detail: detail() },
      '/admin/jobs?panel=J-10427',
    );

    expect(screen.getByTestId('panel-body')).toBeDefined();
    expect(screen.getByRole('button', { name: 'Close details' })).toBeDefined();
  });

  it('без пропа detail шухляди немає навіть із ?panel= в адресі', () => {
    show({ header: { title: 'Jobs' }, table: table() }, '/admin/jobs?panel=J-10427');

    expect(screen.queryByRole('dialog')).toBeNull();
  });
});

describe('ListPage не знає конкретних реалізацій переліку', () => {
  it('фільтри й таблиця — довільні вузли, не FilterBar/DataTable', () => {
    function Custom(): JSX.Element {
      return <section data-testid="custom">Власне подання</section>;
    }

    show({ header: { title: 'Jobs' }, table: <Custom /> });

    expect(screen.getByTestId('custom')).toBeDefined();
  });
});

/*
 * WCAG 2.4.3: `ListPage` removes the drawer from the tree together with `?panel=`, and
 * Mantine's `returnFocus` (which acts only on close) did not make it in time - focus fell on
 * `body`. The drawer itself returns it to whoever opened it.
 */
describe('ListPage: фокус після демонтажу шухляди', () => {
  it('повертається на кнопку, що відкрила', async () => {
    function Harness({ open }: { open: boolean }): JSX.Element {
      return (
        <MantineProvider theme={theme}>
          <MemoryRouter initialEntries={[open ? '/admin/jobs?panel=J-10427' : '/admin/jobs']}>
            <button type="button" data-testid="opener">
              open
            </button>
            {open && <ListPage header={{ title: 'Jobs' }} table={table()} detail={detail()} />}
          </MemoryRouter>
        </MantineProvider>
      );
    }

    // The button is in a separate node that survives remounting of the harness.
    const opener = document.createElement('button');
    document.body.append(opener);
    opener.focus();

    const view = render(<Harness open />);
    expect(screen.getByTestId('panel-body')).toBeDefined();

    // Focus went into the drawer, then the drawer disappeared along with its content.
    screen.getByRole('button', { name: 'Close details' }).focus();
    view.rerender(<Harness open={false} />);
    await new Promise((resolve) => setTimeout(resolve, 10));

    expect(document.activeElement).toBe(opener);
    opener.remove();
  });
});

