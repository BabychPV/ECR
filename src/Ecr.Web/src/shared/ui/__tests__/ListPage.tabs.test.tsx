import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { ListPage, type ListPageProps } from '@/shared/ui/ListPage';
import { ListTabs } from '@/shared/ui/ListTabs';

/**
 * List template tabs: the first tab is the list itself (metrics strip, filters, table), the rest are their own content
 * instead of it. The page header and the row drawer stay outside the tabs.
 *
 * ⛔ Mutation: draw the list outside `Tabs.Panel` - the second test goes red (the log filters are visible on the statistics tab).
 */
function show(value: string, onChange: (next: string) => void = () => undefined, over: Partial<ListPageProps> = {}, url = '/admin/jobs'): void {
  render(
    <MantineProvider theme={theme}>
      <MemoryRouter initialEntries={[url]}>
        <ListPage
          header={{ title: 'Jobs' }}
          filters={<div data-testid="filters">filters</div>}
          table={<div data-testid="table">table</div>}
          wrapList={(list) => (
            <ListTabs
              value={value}
              onChange={onChange}
              list={{ value: 'journal', label: 'Journal' }}
              others={[{ value: 'stats', label: 'Statistics', content: <div data-testid="stats">stats</div> }]}
            >
              {list}
            </ListTabs>
          )}
          {...over}
        />
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(cleanup);

describe('ListPage: вкладки', () => {
  it('вкладка переліку: фільтри й таблиця є, вмісту іншої вкладки в DOM немає', () => {
    show('journal');

    expect(screen.getByRole('tab', { name: 'Journal' }).getAttribute('aria-selected')).toBe('true');
    expect(screen.queryByTestId('filters')).not.toBeNull();
    expect(screen.queryByTestId('table')).not.toBeNull();
    expect(screen.queryByTestId('stats')).toBeNull();
  });

  it('інша вкладка: її вміст замість переліку; заголовок сторінки на місці', () => {
    show('stats');

    expect(screen.getByRole('tab', { name: 'Statistics' }).getAttribute('aria-selected')).toBe('true');
    expect(screen.queryByTestId('stats')).not.toBeNull();
    expect(screen.queryByTestId('filters')).toBeNull();
    expect(screen.queryByTestId('table')).toBeNull();
    expect(screen.getByRole('heading', { name: 'Jobs' })).toBeDefined();
  });

  it('клац по вкладці повідомляє сторінку — стан вкладки тримає вона (адреса), а не шаблон', () => {
    const onChange = vi.fn();
    show('journal', onChange);

    fireEvent.click(screen.getByRole('tab', { name: 'Statistics' }));

    expect(onChange).toHaveBeenCalledWith('stats');
    // The page did not change the value - the template did not switch the tab itself.
    expect(screen.queryByTestId('stats')).toBeNull();
  });

  it('шторка рядка відкрита незалежно від вкладки', () => {
    show(
      'stats',
      undefined,
      { detail: { panelId: 'J-1', title: 'J-1', closeLabel: 'Close details', children: <p data-testid="panel-body">body</p> } },
      '/admin/jobs?panel=J-1',
    );

    expect(screen.queryByTestId('panel-body')).not.toBeNull();
  });
});
