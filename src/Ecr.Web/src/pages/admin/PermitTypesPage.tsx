import { Suspense, useMemo, useState, type JSX } from 'react';
import { Box, Button, Stack } from '@mantine/core';
import { useNavigate } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { DataTable } from '@/shared/ui/DataTable';
import { FilterBar } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { StatStrip } from '@/shared/ui/StatStrip';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import type { PermitTypeListItem } from '@/features/permits/api/types';
import { useMayEditPermitTypes } from '@/features/permits/permitRights';
import { EditorParams } from '@/features/permits/typeEditor/editorActions';
import { typeEditorPath } from '@/features/permits/shell/permitPaths';
import { PermitsSubnav } from '@/features/permits/shell/PermitsSubnav';
import { typeColumns } from '@/features/permits/types/TypesListColumns';
import { categoryLabel, categoryOptions, filterTypes, listStats } from '@/features/permits/types/typesListModel';
import { useAllPermitTypes } from '@/features/permits/types/useTypes';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The wizard is a lazy chunk: Mantine `Modal` and form fields are not needed until the person clicks
 * "New type", and the route chunk is under the D-132 budget.
 */
const NewTypeWizard = lazyPart(async () => ({
  default: (await import('@/features/permits/types/NewTypeWizard')).NewTypeWizard,
}), DialogNotLoaded);

/**
 * Permit types (`/admin/permits/types`, PM-08a; mockup `screens-permits.js` §3): a header with the single
 * action "New type", a section strip, a stats strip (types · tables · with unpublished changes),
 * search and category filter, a table; clicking a row opens the type editor.
 *
 * ⚠ The `ListPage` structure (header → strip → filters → table), assembled without it, as in
 * `RegistriesList`: the Permits section strip sits BETWEEN the header and the stats, and `ListPage` has
 * no room for it; `data-list-*` are the same. Search, category and stat live in the URL (`?q=`, `?category=`,
 * `?stat=`, FR-14.29).
 */
export function PermitTypesPage(): JSX.Element {
  const navigate = useNavigate();
  const setParams = useUrlParamsSetter();
  const types = useAllPermitTypes();
  const [query] = useUrlState('q');
  const [category] = useUrlState('category');
  const [statParam, setStat] = useUrlState('stat');
  const [wizardOpen, setWizardOpen] = useState(false);
  const [wizardMounted, setWizardMounted] = useState(false);

  const stat = statParam === 'draft' ? statParam : null;
  const all = useMemo(() => types.data ?? [], [types.data]);
  const hasTypes = all.length > 0;
  // ⛔ `undefined` stays `undefined`: "not arrived yet" ≠ "no types".
  const rows = useMemo(
    () =>
      types.data === undefined
        ? undefined
        : filterTypes(types.data, { needle: query ?? '', category: category ?? '', stat }),
    [types.data, query, category, stat],
  );
  const stats = useMemo(() => listStats(all), [all]);
  // ⛔ In simulation the session is read-only (`isSimulation`): creating a type is blocked, like the rest of the writes.
  const mayCreate = useMayEditPermitTypes();
  const columns = useMemo(
    () =>
      typeColumns(
        mayCreate
          ? (item) => void navigate(`${typeEditorPath(item.code)}?${EditorParams.dialog}=delete-type`)
          : undefined,
      ),
    [mayCreate, navigate],
  );
  const openWizard = (): void => {
    setWizardMounted(true);
    setWizardOpen(true);
  };

  return (
    <Stack gap="md" data-list-page="">
      <PageHeader
        title={t('permits.types.title')}
        description={t('permits.types.subtitle')}
        primary={mayCreate ? { label: t('permits.types.new'), onClick: openWizard } : undefined}
      />
      <PermitsSubnav current="types" />

      {/* `D15-06`: with no type at all, no stats and no filters - only the table empty state. */}
      {hasTypes && (
        <StatStrip
          label={t('permits.types.stats.aria')}
          active={stat}
          onSelect={setStat}
          items={[
            { id: 'all', label: t('permits.types.stat.all'), value: stats.types, filter: false },
            { id: 'tables', label: t('permits.types.stat.tables'), value: stats.tables, filter: false },
            { id: 'draft', label: t('permits.types.stat.draft'), value: stats.draft, tone: 'warning' },
          ]}
        />
      )}

      {hasTypes && (
        <Box data-list-filters="">
          <FilterBar
            search={{
              label: t('permits.types.search.label'),
              placeholder: t('permits.types.search.placeholder'),
            }}
            filters={[
              {
                id: 'category',
                label: t('permits.types.filter.category'),
                placeholder: t('permits.types.filter.categoryAll'),
                options: categoryOptions(all).map((value) => ({ value, label: categoryLabel(value) })),
              },
            ]}
            clearLabel={t('filters.clear')}
          />
        </Box>
      )}

      <Box data-list-table="">
        <DataTable<PermitTypeListItem>
          columns={columns}
          rows={rows}
          rowKey={(item) => item.code}
          isPending={types.isPending}
          error={types.error}
          onRetry={() => void types.refetch()}
          filtered={(query ?? '').trim().length > 0 || (category ?? '').length > 0 || stat !== null}
          emptyTitle={t('permits.types.empty.title')}
          emptyHint={t('permits.types.empty.hint')}
          emptyHeadingOrder={2}
          emptyAction={mayCreate ? <Button onClick={openWizard}>{t('permits.types.new')}</Button> : undefined}
          noMatchTitle={t('permits.types.noMatches')}
          // ⛔ One navigation for all parameters: several setters in a row would lose changes (`useUrlState.ts`).
          onClearFilters={() => setParams({ q: null, category: null, stat: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(item) => void navigate(typeEditorPath(item.code))}
        />
      </Box>

      {wizardMounted && (
        <Suspense fallback={null}>
          <NewTypeWizard opened={wizardOpen} types={all} onClose={() => setWizardOpen(false)} />
        </Suspense>
      )}
    </Stack>
  );
}
