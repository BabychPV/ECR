import { useMemo, type JSX, type ReactNode } from 'react';
import { Tabs } from '@mantine/core';
import { useLocation } from 'react-router-dom';
import { formatNumber } from '@/shared/format';
import { useUrlParamsSetter } from '@/shared/ui/useUrlState';
import { connectionOf, impliedTab, ListParams, RunPanelPrefix } from './place';

export interface PaneTab {
  readonly value: string;
  readonly label: string;
  readonly count?: number | null;
  readonly render: () => ReactNode;
}

/**
 * Tabs of the right side: the choice is in `?tab=` (the first one leaves the address clean), only the open one is drawn, so its lists are
 * asked for only when they are looked at.
 */
export function PaneTabs({ tabs, label, initial }: { readonly tabs: readonly PaneTab[]; readonly label: string; readonly initial?: string }): JSX.Element {
  const { search } = useLocation();
  const setParams = useUrlParamsSetter();
  const params = useMemo(() => new URLSearchParams(search), [search]);
  const known = (value: string | null | undefined): string | undefined => tabs.find((tab) => tab.value === value)?.value;
  // A tab that is unknown or not allowed gives the first one, not an empty page.
  const value = known(params.get('tab')) ?? known(impliedTab(params)) ?? known(initial) ?? tabs[0]?.value ?? '';

  const choose = (next: string | null): void => {
    if (next === null || next === value) return;
    const run = params.get('panel')?.startsWith(RunPanelPrefix) === true;
    setParams({
      ...ListParams,
      tab: next === (initial ?? tabs[0]?.value) ? null : next,
      // An open run belongs to the list that is left.
      ...(run ? { panel: connectionOf(params), connection: null } : {}),
    });
  };

  return (
    <Tabs value={value} onChange={choose} keepMounted={false} className="ecr-src-tabs">
      <Tabs.List aria-label={label}>
        {tabs.map((tab) => (
          <Tabs.Tab key={tab.value} value={tab.value} data-sources-tab={tab.value}>
            {tab.label}
            {tab.count != null && (
              // The number is for the eye; the name of the tab stays its name.
              <span className="ecr-src-muted" aria-hidden="true" data-tab-count="">{` ${formatNumber(tab.count)}`}</span>
            )}
          </Tabs.Tab>
        ))}
      </Tabs.List>
      {tabs.map((tab) => (
        <Tabs.Panel key={tab.value} value={tab.value} pt="sm">
          {tab.value === value && tab.render()}
        </Tabs.Panel>
      ))}
    </Tabs>
  );
}
