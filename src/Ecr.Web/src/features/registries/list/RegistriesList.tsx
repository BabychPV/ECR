import { Suspense, useMemo, useState, type JSX, type MouseEvent } from 'react';
import { Anchor, Badge, Box, Button, Group, Stack } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { LazyCreateRegistryModal } from '@/features/registries/lazyDialogs';
import { SourceKindSwitch } from '@/features/registries/SourceKindSwitch';
import { t } from '@/shared/i18n';
import { formatNumber } from '@/shared/format';
import { can, useSession } from '@/shared/session/useSession';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatStrip, type StatItem, type StatStripItems } from '@/shared/ui/StatStrip';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import {
  changedThisMonth,
  hasAny,
  hasField,
  isSynced,
  matchesSearch,
  matchesStat,
  parseStat,
  registryName,
  sourceKindLabel,
  type RegistryListItem,
} from './registryList';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The drawer is a lazy chunk: the Mantine `Drawer` and "where used" are not needed
 * until a row is opened, and the route chunk is under the D-132 budget.
 */
const RegistryDetailDrawer = lazyPart(async () => ({
  default: (await import('./RegistryDetailDrawer')).RegistryDetailDrawer,
}), DialogNotLoaded);

/**
 * The registry list (`UI-35`; mockup `screens-data.js` `/admin/registries`,
 * `KIT.md` §3 "list page"): a header with one main action, a strip of
 * metrics, a filter row, a table and a drawer by `?panel=<code>`.
 *
 * ⛔ Previously the entry to a registry was only a `Select` in the header — nobody gave an overview of
 * "what exists". The registry page (`?code=`) stayed as it was: it is the place for actions
 * on entries (validity window, deletion, import, impact), and the drawer leads there.
 */
export function RegistriesList(): JSX.Element {
  const session = useSession();
  const [, setCode] = useUrlState('code');
  const [query] = useUrlState('q');
  const setParams = useUrlParamsSetter();
  const [statParam, setStat] = useUrlState('stat');
  /*
   * ⚠ `?panel=` is read here directly, not via `useDetailPanel`/`ListPage`: both
   * pull `DetailDrawer` (and with it the Mantine `Drawer`) into the route chunk, and
   * a lazy drawer would save nothing (+6.7 KB to RegistriesPage, D-132).
   */
  const [panel, setPanel] = useUrlState('panel');
  const [creating, setCreating] = useState(false);

  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryListItem[]>('/api/v1/registries'),
  });

  const stat = parseStat(statParam);
  const needle = (query ?? '').trim().toLowerCase();

  // ⛔ `undefined` stays `undefined`: "not arrived yet" ≠ "no registries".
  const rows = useMemo(
    () =>
      registries.data?.filter(
        (registry) => matchesStat(registry, stat) && matchesSearch(registry, needle),
      ),
    [registries.data, stat, needle],
  );

  const all = registries.data ?? [];
  const opened = panel === null ? undefined : registries.data?.find((registry) => registry.code === panel);
  const canCreate = can(session.data, 'Registry.EditDefinition');
  // ⛔ In a simulation the session only reads (`isSimulation`): registry creation is blocked, like the rest of the writes.
  const mayCreate = canCreate && session.data?.isSimulation !== true;

  /*
   * ⚠ Focus returns to the name in the row the drawer was opened from: the drawer
   * is lazy, so the `returnFocus` of the Drawer on the first opening may not know
   * the opener. The lookup by attribute — after rendering without `?panel=`.
   */
  const closeDrawer = (code: string): void => {
    window.setTimeout(() => {
      Array.from(document.querySelectorAll<HTMLElement>('[data-registry-open]'))
        .find((node) => node.dataset.registryOpen === code)
        ?.focus();
    }, 0);
  };

  const showEntries = hasAny(all, (registry) => registry.entryCount);
  const showUsedIn = hasAny(all, (registry) => registry.usedInColumns);
  const showUpdated = hasField(all, 'dataChangedAt');
  const showState = hasAny(all, (registry) => registry.hasDraft);

  const columns: readonly DataTableColumn<RegistryListItem>[] = [
    {
      key: 'registry',
      label: t('registries.list.registry'),
      minWidth: 220,
      sortValue: registryName,
      render: (registry) => (
        <TwoLine
          primary={
            <Anchor
              component="button"
              type="button"
              size="sm"
              data-registry-open={registry.code}
              onClick={(event: MouseEvent) => {
                event.stopPropagation();
                setPanel(registry.code);
              }}
            >
              {registryName(registry)}
            </Anchor>
          }
          secondary={registry.code}
          mono
        />
      ),
    },
    // ⛔ `D15-06`: the aggregate column — only when the server returned it for at least one row.
    ...(showEntries
      ? [
          {
            key: 'entryCount',
            label: t('registries.list.entries'),
            num: true,
            sortValue: (registry: RegistryListItem) => registry.entryCount ?? null,
            render: (registry: RegistryListItem) =>
              registry.entryCount === null || registry.entryCount === undefined ? '—' : formatNumber(registry.entryCount),
          } satisfies DataTableColumn<RegistryListItem>,
        ]
      : []),
    {
      key: 'fields',
      label: t('registries.fields'),
      num: true,
      sortValue: (registry) => registry.fields.length,
      render: (registry) => String(registry.fields.length),
    },
    ...(showUsedIn
      ? [
          {
            key: 'usedInColumns',
            label: t('registries.list.usedIn'),
            num: true,
            title: t('registries.list.usedInHint'),
            sortValue: (registry: RegistryListItem) => registry.usedInColumns ?? null,
            // ⚠ Zero is data ("nowhere"), `null` is "don't know" (no right): different labels.
            render: (registry: RegistryListItem) =>
              registry.usedInColumns === null || registry.usedInColumns === undefined
                ? '—'
                : String(registry.usedInColumns),
          } satisfies DataTableColumn<RegistryListItem>,
        ]
      : []),
    ...(showUpdated
      ? [
          {
            key: 'dataChangedAt',
            label: t('registries.list.updated'),
            sortValue: (registry: RegistryListItem) => registry.dataChangedAt ?? null,
            render: (registry: RegistryListItem) => (
              <Timestamp value={registry.dataChangedAt} dateOnly />
            ),
          } satisfies DataTableColumn<RegistryListItem>,
        ]
      : []),
    ...(showState
      ? [
          {
            key: 'hasDraft',
            label: t('registries.list.state'),
            sortValue: (registry: RegistryListItem) =>
              registry.hasDraft === null || registry.hasDraft === undefined ? null : Number(registry.hasDraft),
            render: (registry: RegistryListItem) =>
              registry.hasDraft === null || registry.hasDraft === undefined ? (
                '—'
              ) : (
                <StatusBadge kind="version" state={registry.hasDraft ? 'Draft' : 'Published'} quiet />
              ),
          } satisfies DataTableColumn<RegistryListItem>,
        ]
      : []),
    {
      key: 'traits',
      label: t('registries.list.traits'),
      sortable: false,
      render: (registry) =>
        registry.isTemporal || registry.isHierarchical || isSynced(registry) ? (
          <Group gap="xs" wrap="wrap">
            {/* ⚠ `tt="none"`: quiet marks of the mockup (`StatusBadge` quiet), not Mantine caps.
                ⚠ `variant="default"` — neutral, without colour fill: colour only for problems
                (KIT §1.3; batch-4 check against the mockup, item 17). */}
            {registry.isTemporal && (
              <Badge variant="default" tt="none" data-registry-trait="temporal">
                {t('registries.temporal')}
              </Badge>
            )}
            {registry.isHierarchical && (
              <Badge variant="default" tt="none" data-registry-trait="hierarchical">
                {t('registries.hierarchical')}
              </Badge>
            )}
            {isSynced(registry) && (
              <Badge variant="default" tt="none" data-registry-trait="synced">
                {sourceKindLabel(registry.sourceKind)}
              </Badge>
            )}
          </Group>
        ) : null,
    },
  ];

  const hasRegistries = all.length > 0;

  return (
    /* ⚠ The structure of `ListPage` (header → strip → filters → table → drawer), assembled
       without it itself — see `?panel=` above. `data-list-page` is the same. */
    <Stack gap="md" data-list-page="">
      <PageHeader
        title={t('registries.title')}
        count={registries.data === undefined ? undefined : all.length}
        description={t('registries.list.subtitle')}
        primary={
          mayCreate ? { label: t('registries.newRegistry'), onClick: () => setCreating(true) } : undefined
        }
        // ⚠ Switching the master by a set (`FR-13.10`) — a node of its own with a dialog, not a `HeaderAction`.
        actions={can(session.data, 'Integration.Manage') ? <SourceKindSwitch registries={all} /> : undefined}
      />

      {/* `D15-06`: without registries there is no strip or filters — only the table empty state. */}
      {hasRegistries && (
        <StatStrip
          label={t('registries.list.stats')}
          active={stat}
          onSelect={setStat}
          items={statItems(all, showEntries, showUsedIn, showUpdated)}
        />
      )}

      {hasRegistries && (
        <Box data-list-filters="">
          <FilterBar
            search={{
              label: t('registries.search'),
              param: 'q',
              placeholder: t('registries.list.searchPlaceholder'),
            }}
            clearLabel={t('filters.clear')}
          />
        </Box>
      )}

      <Box data-list-table="">
        <DataTable<RegistryListItem>
          columns={columns}
          rows={rows}
          rowKey={(registry) => registry.code}
          isPending={registries.isPending}
          error={registries.error}
          onRetry={() => void registries.refetch()}
          filtered={needle.length > 0 || stat !== null}
          emptyTitle={t('registries.empty')}
          emptyHint={t('registries.emptyHint')}
          emptyAction={
            mayCreate ? (
              <Button onClick={() => setCreating(true)}>{t('registries.newRegistry')}</Button>
            ) : undefined
          }
          noMatchTitle={t('registries.list.noMatches')}
          // ⛔ One transition for both parameters: two setters in a row would lose changes (`useUrlState.ts`).
          onClearFilters={() => setParams({ q: null, stat: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(registry) => setPanel(registry.code)}
          selectedKey={opened?.code}
        />
      </Box>

      {opened !== undefined && (
        <Suspense fallback={null}>
          <RegistryDetailDrawer
            key={opened.code}
            registry={opened}
            canSeeUsage={canCreate}
            onClose={() => closeDrawer(opened.code)}
          />
        </Suspense>
      )}

      <LazyCreateRegistryModal opened={creating} onClose={() => setCreating(false)} onCreated={setCode} />
    </Stack>
  );
}

/**
 * Strip metrics — in the mockup order (registries · entries · changed this month ·
 * referenced by), each only when the server returned its data; free slots up to
 * the `L4` limit are taken by metrics from existing flags (time-bound, synced from PI AF).
 */
function statItems(
  all: readonly RegistryListItem[],
  showEntries: boolean,
  showUsedIn: boolean,
  showUpdated: boolean,
): StatStripItems {
  const sum = (pick: (row: RegistryListItem) => number | null | undefined): number =>
    all.reduce((total, row) => total + (pick(row) ?? 0), 0);

  const first: StatItem = { id: 'all', label: t('registries.list.statAll'), value: all.length, filter: false };
  const rest: StatItem[] = [];

  if (showEntries) {
    rest.push({ id: 'entries', label: t('registries.list.statEntries'), value: sum((row) => row.entryCount), filter: false });
  }
  if (showUpdated) {
    rest.push({ id: 'changed', label: t('registries.list.statChanged'), value: all.filter((row) => changedThisMonth(row)).length });
  }
  if (showUsedIn) {
    rest.push({ id: 'used', label: t('registries.list.statUsedIn'), value: sum((row) => row.usedInColumns), filter: false });
  }

  const fallback: StatItem[] = [
    { id: 'temporal', label: t('registries.temporal'), value: all.filter((row) => row.isTemporal).length },
    { id: 'external', label: t('registries.list.statExternal'), value: all.filter(isSynced).length },
  ];

  const [b, c, d] = [...rest, ...fallback];

  // ⚠ A tuple ≤ 4 (`L4` in the type): `rest` + `fallback` gives at least two metrics.
  return d === undefined ? (c === undefined ? [first, b!] : [first, b!, c]) : [first, b!, c!, d];
}
