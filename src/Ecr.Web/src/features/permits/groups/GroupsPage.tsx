import { Suspense, useCallback, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { Box, Button, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DataTable } from '@/shared/ui/DataTable';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatStrip } from '@/shared/ui/StatStrip';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { useSession } from '@/shared/session/useSession';
import { useMayEditPermitTypes } from '../permitRights';
import { PermitsSubnav } from '../shell/PermitsSubnav';
import type { PermitGroupDto } from './groupsApi';
import { groupColumns } from './GroupsColumns';
import { NewGroupPanel, filterGroups, groupName, groupsStatParam, groupsStats } from './groupsModel';
import { usePermitGroups } from './useGroups';
import { DrawerNotLoaded } from '@/shared/ui/drawerNotLoaded';
import { lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * The group drawer is a separate chunk (`D-132`): opened by clicking a row or "New group", and it pulled into the route
 * Mantine `Drawer`/`MultiSelect`/`Switch`/`Textarea`, the type list and confirmation. It is loaded in advance,
 * as soon as the list arrives (see `useEffect` below). The style is `loadX`/`lazy(async () => ...)`, like
 * `BusinessKeyChangeAction.tsx`.
 */
const loadGroupDrawer = () => import('./GroupDrawer');
const GroupDrawer = lazyPart(async () => ({ default: (await loadGroupDrawer()).GroupDrawer }), DrawerNotLoaded);

/**
 * Permit type groups (`/admin/permits/groups`): a named set of PUBLISHED types that becomes the target choice list
 * Lookup in templates and sheets. Structure - as in "Lists": header → section strip → indicators → search → table; a click on a
 * row opens the drawer (`?panel=<code>`), "New group" - `?panel=_new`.
 *
 * Mockup: KIT §6.4/§6.5/§6.8/§6.9. There is no Groups screen in the mockup - this is a neutral default by analogy with Lists
 * (needs a mockup decision). Reading - `Registry.View`; management - `Permit.EditType` (without the right there are no buttons).
 */
export function GroupsPage(): JSX.Element {
  const groups = usePermitGroups();
  const setParams = useUrlParamsSetter();
  const [query] = useUrlState('q');
  const [statParam, setStat] = useUrlState('stat');
  // ⚠ `?panel=` — via `useUrlState`, not `useDetailPanel` from `DetailDrawer`: that pulled Mantine `Drawer` into
  // the route although the drawer is lazy. The key is the same — `panel`.
  const [panel] = useUrlState('panel');
  const canEdit = useMayEditPermitTypes();

  const stat = groupsStatParam(statParam);
  const all = useMemo(() => groups.data ?? [], [groups.data]);
  const rows = useMemo(
    () => (groups.data === undefined ? undefined : filterGroups(groups.data, { needle: query ?? '', stat })),
    [groups.data, query, stat],
  );
  const stats = useMemo(() => groupsStats(all), [all]);
  const columns = useMemo(() => groupColumns(), []);
  const opened: PermitGroupDto | undefined = all.find((group) => group.code === panel);
  const hasGroups = all.length > 0;
  const openNew = (): void => setParams({ panel: NewGroupPanel });

  // The drawer chunk — in advance, as soon as the list exists: the first click opens it without waiting for the network.
  const listed = groups.data !== undefined;
  useEffect(() => {
    if (listed) preloadPart(loadGroupDrawer);
  }, [listed]);

  // A click on a row of ANOTHER record on a wide screen (no dimming) would remount the drawer `key={code}` and silently
  // lose unsaved changes: with unsaved changes, first the same "Discard" confirmation as when closing the drawer.
  const dirtyRef = useRef(false);
  const [switchTo, setSwitchTo] = useState<string | null>(null);
  const openRow = (code: string): void => {
    if (code === panel) return;
    if (dirtyRef.current) setSwitchTo(code);
    else setParams({ panel: code });
  };
  // The address changed (another record, closing, a dead `?panel=`) - the switch request is stale.
  useEffect(() => setSwitchTo(null), [panel]);
  const answerSwitch = (discard: boolean): void => {
    const next = switchTo;
    setSwitchTo(null);
    if (discard && next !== null) setParams({ panel: next });
  };
  const onDirtyChange = useCallback((dirty: boolean): void => {
    dirtyRef.current = dirty;
  }, []);

  // A dead `?panel=` (`_new` without the right, a nonexistent code, the group deleted elsewhere) does not stay in the address: there is no drawer,
  // and going back through history would give the same empty screen. We wait until both the groups and the profile arrive:
  // before the profile `canEdit` is falsely `false`, and a valid `?panel=_new` would be cleared prematurely.
  const session = useSession();
  const profileKnown = session.data !== undefined;
  const dead = panel !== null && opened === undefined && !(panel === NewGroupPanel && canEdit);
  useEffect(() => {
    if (dead && groups.data !== undefined && profileKnown) setParams({ panel: null });
  }, [dead, groups.data, profileKnown, setParams]);

  return (
    <Stack gap="md" data-list-page="" data-groups-page="">
      <PageHeader
        title={t('permits.groups.title')}
        description={t('permits.groups.description')}
        primary={canEdit ? { label: t('permits.groups.new'), onClick: openNew } : undefined}
      />
      <PermitsSubnav current="groups" />
      {!canEdit && (
        <Text size="sm" c="dimmed" data-groups-readonly="">
          {t('permits.groups.readOnly')}
        </Text>
      )}

      {hasGroups && (
        <StatStrip
          label={t('permits.groups.stats.aria')}
          active={stat === '' ? null : stat}
          onSelect={setStat}
          items={[
            { id: 'all', label: t('permits.groups.stat.all'), value: stats.all, filter: false },
            { id: 'active', label: t('permits.groups.stat.active'), value: stats.active },
            { id: 'inactive', label: t('permits.groups.stat.inactive'), value: stats.inactive, tone: 'warning' },
          ]}
        />
      )}

      {hasGroups && (
        <Box data-list-filters="">
          <FilterBar
            search={{ label: t('permits.groups.search.label'), placeholder: t('permits.groups.search.placeholder') }}
            clearLabel={t('filters.clear')}
          />
        </Box>
      )}

      <Box data-list-table="">
        <DataTable<PermitGroupDto>
          columns={columns}
          rows={rows}
          rowKey={(group) => group.code}
          isPending={groups.isPending}
          error={groups.error}
          onRetry={() => void groups.refetch()}
          filtered={(query ?? '').trim().length > 0 || stat !== ''}
          emptyTitle={t('permits.groups.empty.title')}
          emptyHint={t('permits.groups.empty.hint')}
          emptyHeadingOrder={2}
          emptyAction={canEdit ? <Button onClick={openNew}>{t('permits.groups.new')}</Button> : undefined}
          noMatchTitle={t('permits.groups.noMatches')}
          onClearFilters={() => setParams({ q: null, stat: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(group) => openRow(group.code)}
          // The cells have no link to the drawer - the row must be openable by keyboard (Tab -> Enter/Space).
          rowFocusable
          rowLabel={(group) => groupName(group)}
        />
      </Box>

      <Suspense fallback={null}>
        {panel === NewGroupPanel && canEdit && (
          <GroupDrawer key={NewGroupPanel} group={null} canEdit onDirtyChange={onDirtyChange} switchRequested={switchTo !== null} onSwitchAnswer={answerSwitch} />
        )}
        {opened !== undefined && (
          <GroupDrawer key={opened.code} group={opened} canEdit={canEdit} onDirtyChange={onDirtyChange} switchRequested={switchTo !== null} onSwitchAnswer={answerSwitch} />
        )}
      </Suspense>
    </Stack>
  );
}
