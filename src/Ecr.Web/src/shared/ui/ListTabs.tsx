import type { JSX, ReactNode } from 'react';
import { Stack, Tabs } from '@mantine/core';

/** Вкладки сторінки-переліку. Вибрана вкладка — стан сторінки (зазвичай `?tab=` в адресі). */
export interface ListTabsProps {
  /** Вибрана вкладка. */
  readonly value: string;
  readonly onChange: (value: string) => void;

  /** Вкладка, що несе сам перелік (показники, фільтри, таблицю). */
  readonly list: { readonly value: string; readonly label: string };

  /** Інші вкладки; вміст невибраної не монтується. */
  readonly others: readonly { readonly value: string; readonly label: string; readonly content: ReactNode }[];

  /** Тіло переліку — те, що `ListPage` передає у `wrapList`. */
  readonly children: ReactNode;
}

/**
 * Вкладки під шапкою сторінки-переліку: перелік — одна з них, решта несуть власний вміст (напр. «Statistics» на екрані
 * задач). Підключається через `ListPage.wrapList`, окремим модулем — щоб `Tabs` не потрапляв у маршрути без вкладок.
 */
export function ListTabs({ value, onChange, list, others, children }: ListTabsProps): JSX.Element {
  return (
    <Tabs value={value} onChange={(next) => next !== null && onChange(next)} keepMounted={false} data-list-tabs="">
      <Tabs.List mb="md">
        <Tabs.Tab value={list.value}>{list.label}</Tabs.Tab>
        {others.map((tab) => (
          <Tabs.Tab key={tab.value} value={tab.value}>
            {tab.label}
          </Tabs.Tab>
        ))}
      </Tabs.List>

      <Tabs.Panel value={list.value}>
        <Stack gap="md">{children}</Stack>
      </Tabs.Panel>
      {others.map((tab) => (
        <Tabs.Panel key={tab.value} value={tab.value}>
          {tab.content}
        </Tabs.Panel>
      ))}
    </Tabs>
  );
}
