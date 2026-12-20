import { useMemo, type JSX } from 'react';
import { Box, Stack, Text } from '@mantine/core';
import { useNavigate } from 'react-router-dom';
import { SystemRegistryRole, systemRegistryCode, useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { t } from '@/shared/i18n';
import { DataTable } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { PermitsPaths } from '../shell/permitPaths';
import { PermitsSubnav } from '../shell/PermitsSubnav';
import { ListDrawer } from './ListDrawer';
import { listColumns } from './ListsColumns';
import { filterLists, kindParam, kindShortLabel, ListKinds, listsStats, type ListRow } from './listsModel';
import { useLists } from './useLists';
import './lists.css';

/**
 * Permit pick lists (`/admin/permits/lists`, PM-08d; mockup `screens-permits.js` screen «Lists»).
 * Structure — per KIT.md §3 «List page template»: a header with one sentence → section strip → search and origin → table;
 * a row click opens a drawer (`?panel=`). Kind counters sit in the «Kind» filter options, there is no separate indicator strip.
 * Search and kind live in the address.
 *
 * Data — one request `GET /permit-lists` (PM-08e; earlier the definition of each type was read separately). Values can be edited
 * in the drawer if the server returned `editable`; without the right `permits.lists.readOnly` stands under the header.
 * The NAE tree is not a flat list: the row leads to the «NAE structure» tab, not to the values drawer.
 */
export function ListsPage(): JSX.Element {
  const data = useLists();
  const navigate = useNavigate();
  const setParams = useUrlParamsSetter();
  const [query] = useUrlState('q');
  const [kindFilter] = useUrlState('kind');
  const [panel] = useDetailPanel();

  const kind = kindParam(kindFilter);
  const all = useMemo(() => data.rows ?? [], [data.rows]);
  const rows = useMemo(
    () => (data.rows === undefined ? undefined : filterLists(data.rows, { needle: query ?? '', kind })),
    [data.rows, query, kind],
  );
  const stats = useMemo(() => listsStats(all), [all]);
  // ✎ no-hardcode-templates PR9b: the NAE tree — by the role `nae.tree` (the code is given by the server).
  const systemCodes = useSystemRegistryCodes();
  const naeRegistryCode = systemRegistryCode(systemCodes.data, SystemRegistryRole.NaeTree);
  const columns = useMemo(() => listColumns(naeRegistryCode), [naeRegistryCode]);
  const opened: ListRow | undefined = all.find((row) => row.id === panel);
  const hasLists = all.length > 0;
  // Rights are decided by the server for each list; the «read only» hint is true only when there is nothing to edit.
  const canEdit = all.some((row) => row.editable);

  return (
    <Stack gap="md" data-list-page="">
      <PageHeader
        title={t('permits.lists.title')}
        description={t('permits.lists.description')}
        secondary={[{ label: t('permits.lists.openRegistries'), href: '/admin/registries' }]}
      />
      <PermitsSubnav current="lists" />
      {!canEdit && (
        <Text size="sm" c="dimmed" data-lists-readonly="">
          {t('permits.lists.readOnly')}
        </Text>
      )}

      {hasLists && (
        <Box data-list-filters="">
          <FilterBar
            search={{ label: t('permits.lists.search.label'), placeholder: t('permits.lists.search.placeholder') }}
            filters={[
              {
                id: 'kind',
                label: t('permits.lists.filter.kind'),
                placeholder: t('permits.lists.filter.kindAll'),
                options: ListKinds.map((value) => ({ value, label: `${kindShortLabel(value)} (${String(stats[value])})` })),
              },
            ]}
            clearLabel={t('filters.clear')}
          />
        </Box>
      )}

      <Box data-list-table="">
        <DataTable<ListRow>
          columns={columns}
          rows={rows}
          rowKey={(row) => row.id}
          isPending={data.isPending}
          error={data.error}
          onRetry={data.refetch}
          filtered={(query ?? '').trim().length > 0 || kind !== ''}
          emptyTitle={t('permits.lists.empty.title')}
          emptyHint={t('permits.lists.empty.hint')}
          emptyHeadingOrder={2}
          noMatchTitle={t('permits.lists.noMatches')}
          onClearFilters={() => setParams({ q: null, kind: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(row) => {
            // ✎ #1243 review: while the codes are unknown, the shared list may still be the NAE tree — we open nothing.
            if (systemCodes.isPending && row.kind === 'shared') return;
            if (naeRegistryCode !== null && row.registryCode === naeRegistryCode) void navigate(PermitsPaths.nae);
            else setParams({ panel: row.id });
          }}
          // PUI-1: the cells have no link to the drawer - the row must open from the keyboard (Tab -> Enter/Space).
          rowFocusable
          rowLabel={(row) => row.name}
        />
      </Box>

      {opened !== undefined && <ListDrawer row={opened} />}
    </Stack>
  );
}
