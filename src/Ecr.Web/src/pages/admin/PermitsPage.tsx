import { Suspense, useMemo, useState, type JSX } from 'react';
import { Box, Button, Stack } from '@mantine/core';
import { useNavigate } from 'react-router-dom';
import { language, t } from '@/shared/i18n';
import { DataTable } from '@/shared/ui/DataTable';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatStrip } from '@/shared/ui/StatStrip';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import type { PermitListItem } from '@/features/permits/api/types';
import type { PermitActionTarget } from '@/features/permits/list/PermitLifecycleDialogs';
import { permitColumns } from '@/features/permits/list/PermitsListColumns';
import { useMayWritePermits } from '@/features/permits/list/permitListRights';
import {
  EndingSoonDays,
  FilterStates,
  asPermitStat,
  filterPermits,
  listStats,
  permitHref,
  typeOptions,
  type PermitAction,
} from '@/features/permits/list/permitsListModel';
import { useAllPermits } from '@/features/permits/list/usePermits';
import { permitStateLabel } from '@/features/permits/shell/permitStatus';
import { PermitsSubnav } from '@/features/permits/shell/PermitsSubnav';
import { dialogNotLoaded, DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The wizard and lifecycle dialogs are lazy chunks: Mantine `Modal` and form fields are not needed until the person
 * clicks "New permit" or a row action, and the route chunk is under the D-132 budget.
 */
const NewPermitWizard = lazyPart(async () => ({
  default: (await import('@/features/permits/list/NewPermitWizard')).NewPermitWizard,
}), DialogNotLoaded);
const PermitLifecycleDialogs = lazyPart(async () => ({
  default: (await import('@/features/permits/list/PermitLifecycleDialogs')).PermitLifecycleDialogs,
}), dialogNotLoaded((part: { readonly target: unknown }) => part.target !== null));

/**
 * Permit list (`/admin/permits`, PM-07; mockup `screens-permits.js` §1): a header with the "New permit" action, a strip of
 * sections, stats (permits · active · ending within 120 days · not read by any sheet), search and type
 * and state filters, a table; clicking a row opens the permit page (navigation, not a drawer). Lifecycle actions are in the row
 * menu, only with write permission.
 *
 * ⚠ The `ListPage` structure (header → section strip → stats → filters → table) is assembled without it, as in
 * `PermitTypesPage`: the Permits section strip sits BETWEEN the header and the stats. Search, type, state and stat live
 * in the URL (`?q=`, `?type=`, `?state=`, `?stat=`, FR-14.29).
 */
export function PermitsPage(): JSX.Element {
  const navigate = useNavigate();
  const setParams = useUrlParamsSetter();
  const permits = useAllPermits();
  const [query] = useUrlState('q');
  const [type] = useUrlState('type');
  const [state] = useUrlState('state');
  const [statParam, setStat] = useUrlState('stat');
  const [wizardOpen, setWizardOpen] = useState(false);
  const [wizardMounted, setWizardMounted] = useState(false);
  const [target, setTarget] = useState<PermitActionTarget | null>(null);
  const [dialogsMounted, setDialogsMounted] = useState(false);

  const stat = asPermitStat(statParam);
  const mayWrite = useMayWritePermits();
  const all = useMemo(() => permits.data ?? [], [permits.data]);
  const hasPermits = all.length > 0;
  const lang = language();
  // ⛔ `undefined` stays `undefined`: "not arrived yet" ≠ "no permits".
  const rows = useMemo(
    () =>
      permits.data === undefined
        ? undefined
        : filterPermits(permits.data, { needle: query ?? '', type: type ?? '', state: state ?? '', stat }),
    [permits.data, query, type, state, stat],
  );
  const stats = useMemo(() => listStats(all), [all]);
  const typeFilter = useMemo(() => typeOptions(all, lang), [all, lang]);

  const openWizard = (): void => {
    setWizardMounted(true);
    setWizardOpen(true);
  };
  const runAction = (item: PermitListItem, action: PermitAction): void => {
    setDialogsMounted(true);
    setTarget({ item, action });
  };
  // ⛔ Without write permission there is no actions column at all (hidden, not disabled).
  const columns = useMemo(() => permitColumns(mayWrite ? runAction : undefined), [mayWrite]);

  return (
    <Stack gap="md" data-list-page="">
      <PageHeader
        title={t('nav.permits')}
        primary={mayWrite ? { label: t('permits.empty.new'), onClick: openWizard } : undefined}
      />
      <PermitsSubnav current="permits" />

      {/* `D15-06`: with no permits at all, no stats and no filters - only the table empty state. */}
      {hasPermits && (
        <StatStrip
          label={t('permits.list.stats.aria')}
          active={stat}
          onSelect={setStat}
          items={[
            { id: 'all', label: t('permits.list.stat.all'), value: stats.all, filter: false },
            { id: 'active', label: t('permits.list.stat.active'), value: stats.active },
            {
              id: 'ending',
              label: t('permits.list.stat.ending', { days: EndingSoonDays }),
              value: stats.ending,
              tone: 'warning',
            },
            // ✎ AC-22: "not read by any sheet" is unreadable without explanation - the hint says what it means.
            { id: 'free', label: t('permits.list.stat.free'), value: stats.free, hint: t('permits.list.stat.freeHint') },
          ]}
        />
      )}

      {hasPermits && (
        <Box data-list-filters="">
          <FilterBar
            search={{
              label: t('permits.list.search.label'),
              placeholder: t('permits.list.search.placeholder'),
            }}
            filters={[
              { id: 'type', label: t('permits.list.filter.type'), placeholder: t('permits.list.filter.typeAll'), options: typeFilter },
              {
                id: 'state',
                label: t('permits.list.filter.state'),
                placeholder: t('permits.list.filter.stateAll'),
                options: FilterStates.map((value) => ({ value, label: permitStateLabel(value) })),
              },
            ]}
            clearLabel={t('filters.clear')}
          />
        </Box>
      )}

      <Box data-list-table="">
        <DataTable<PermitListItem>
          columns={columns}
          rows={rows}
          rowKey={(item) => String(item.id)}
          rowLabel={(item) => item.number}
          isPending={permits.isPending}
          error={permits.error}
          onRetry={() => void permits.refetch()}
          filtered={
            (query ?? '').trim().length > 0 || (type ?? '').length > 0 || (state ?? '').length > 0 || stat !== null
          }
          emptyTitle={t('permits.empty.title')}
          emptyHint={t('permits.list.empty.hint')}
          emptyHeadingOrder={2}
          emptyAction={mayWrite ? <Button onClick={openWizard}>{t('permits.empty.new')}</Button> : undefined}
          noMatchTitle={t('permits.list.noMatches')}
          // ⛔ One navigation for all parameters: several setters in a row would lose changes (`useUrlState.ts`).
          onClearFilters={() => setParams({ q: null, type: null, state: null, stat: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(item) => void navigate(permitHref(item.id))}
        />
      </Box>

      {wizardMounted && (
        <Suspense fallback={null}>
          <NewPermitWizard opened={wizardOpen} onClose={() => setWizardOpen(false)} />
        </Suspense>
      )}
      {dialogsMounted && (
        <Suspense fallback={null}>
          <PermitLifecycleDialogs target={target} onClose={() => setTarget(null)} />
        </Suspense>
      )}
    </Stack>
  );
}
