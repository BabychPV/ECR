import type { JSX, ReactNode } from 'react';
import { Stack, Tabs } from '@mantine/core';

/** List page tabs. The selected tab is page state (usually `?tab=` in the address). */
export interface ListTabsProps {
  /** The selected tab. */
  readonly value: string;
  readonly onChange: (value: string) => void;

  /** The tab that carries the list itself (metrics, filters, table). */
  readonly list: { readonly value: string; readonly label: string };

  /** Other tabs; the content of an unselected one is not mounted. */
  readonly others: readonly { readonly value: string; readonly label: string; readonly content: ReactNode }[];

  /** The list body - what `ListPage` passes into `wrapList`. */
  readonly children: ReactNode;
}

/**
 * Tabs under the list page header: the list is one of them, the rest carry their own content (e.g. «Statistics» on the
 * tasks screen). Attached via `ListPage.wrapList`, as a separate module - so that `Tabs` does not end up in routes without tabs.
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
