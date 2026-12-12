import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { ListPage, type ListPageProps } from '@/shared/ui/ListPage';
import { ListTabs } from '@/shared/ui/ListTabs';

/**
 * Вкладки шаблону переліку: перша вкладка — сам перелік (смуга показників, фільтри, таблиця), решта — власний вміст
 * замість нього. Шапка сторінки й шторка рядка лишаються поза вкладками.
 *
 * ⛔ Мутація: малювати перелік поза `Tabs.Panel` — червоний другий тест (фільтри журналу видно на вкладці статистики).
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
    // Сторінка значення не змінила — шаблон сам вкладку не перемкнув.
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
