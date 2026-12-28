import { Suspense, useEffect, type JSX } from 'react';
import { Badge, Button, Menu, Skeleton, Stack, Tabs } from '@mantine/core';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { NotFoundPage } from '@/app/NotFoundPage';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import type { Permit } from '@/features/permits/api/types';
import { DialogParam, readLifecycleDialog } from '@/features/permits/permit/lifecycleDialogIds';
import { localName } from '@/features/permits/permit/names';
import { OverviewTab } from '@/features/permits/permit/OverviewTab';
import { useMayEditPermits } from '@/features/permits/permit/permitDataRights';
import { capabilities, PermitStatus, type PermitCapabilities } from '@/features/permits/permit/permitRules';
import { usePermit, usePermitTypeDefinition, useUnitLabels } from '@/features/permits/permit/permitQueries';
import { PanelParam } from '@/features/permits/permit/tableParams';
import { PermitEditorHead, PermitStateStepper } from '@/features/permits/shell/PermitEditorHead';
import { permitImportPath, PermitsPaths } from '@/features/permits/shell/permitPaths';
import { PermitStateBadge } from '@/features/permits/ui/PermitStateBadge';
import { airOwnTables, airSchemaOf } from '@/features/permits/air/airSchema';
import { lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

// Lifecycle dialogs — a separate chunk: on first display `?dialog=` is empty (route budget, D-132).
const LifecycleDialogs = lazyPart(() =>
  import('@/features/permits/permit/LifecycleDialogs').then((module) => ({ default: module.LifecycleDialogs })),
);

/*
 * Table tab — a separate chunk (route budget, D-132): the wide table, row model and paste parsing
 * (`rc812/rowModel`) are needed only on the table tab, while a permit opens on Overview. While the chunk loads, the tab
 * shows the same skeleton as while the type definition is being read; the header with actions is outside the tab and does not shift.
 * The chunk is pulled in right after a permit with tables is shown, so switching tabs usually does not wait for it.
 */
const loadTableTab = () => import('@/features/permits/permit/TableTab');
const TableTab = lazyPart(() => loadTableTab().then((module) => ({ default: module.TableTab })));

// "Sources & parameters" (NAE plan N3, AIR-ON-AIR) — a separate chunk: needed only for a permit whose type has emission tables (human 02.11:
// the parameter table belongs to the location and region permit, "not as a separate type").
const AirLimitsTab = lazyPart(() => import('@/features/permits/air/AirLimitsTab').then((module) => ({ default: module.AirLimitsTab })));
const AirTabId = 'air';
// P1 07.11 (human): for an AIR permit the source and substance tables are shown by "Sources & parameters" (all fields, row editing), so
// their generic tabs with Add row / Paste / Import file are redundant and hidden. Data and API are the same; other types unchanged.
// ✎ no-hardcode-templates PR9c: codes of these tables come from the server (`useAirSchema`); until they arrive, AIR tables are not shown.

// "Used in" (PERMIT-USAGE): where the permit is chosen as a header or document column value — a separate chunk, like the other tabs.
const PermitUsageTab = lazyPart(() =>
  import('@/features/permits/usage/PermitUsageTab').then((module) => ({ default: module.PermitUsageTab })),
);
const UsageTabId = 'usage';
// = `UsagePeriodParam` from `usageModel.ts` (a literal, so the model does not end up in the page chunk): the filter belongs to the tab.
const UsagePeriodParam = 'period';

const OverviewTabId = 'overview';
const TabParam = 'tab';

interface ActionsProps {
  readonly caps: PermitCapabilities;
  readonly open: (id: string) => void;
  /** AIR-type permit that can be imported into: the "Import parameters…" button next to Renew/More (as in Excel). */
  readonly importTo: number | null;
}

function Actions({ caps, open, importTo }: ActionsProps): JSX.Element | null {
  if (!caps.renew && !caps.activate && !caps.end && !caps.remove && importTo === null) return null;

  return (
    <>
      {importTo !== null && (
        <Button variant="default" component={Link} to={permitImportPath(importTo)} data-permit-import>
          {t('permits.air.import')}
        </Button>
      )}
      {caps.renew && (
        <Button variant="default" onClick={() => open('renew')}>
          {t('permits.page.actions.renew')}
        </Button>
      )}
      {caps.activate && <Button onClick={() => open('activate')}>{t('permits.page.actions.activate')}</Button>}
      {(caps.end || caps.remove) && (
        <Menu position="bottom-end" withinPortal>
          <Menu.Target>
            <Button variant="default" data-permit-more>
              {t('permits.page.actions.more')}
            </Button>
          </Menu.Target>
          <Menu.Dropdown>
            {caps.end && <Menu.Item onClick={() => open('end')}>{t('permits.page.actions.end')}</Menu.Item>}
            {caps.remove && <Menu.Item onClick={() => open('delete')}>{t('permits.page.actions.delete')}</Menu.Item>}
          </Menu.Dropdown>
        </Menu>
      )}
    </>
  );
}

function allowedDialog(dialog: ReturnType<typeof readLifecycleDialog>, caps: PermitCapabilities): boolean {
  switch (dialog) {
    case 'activate':
      return caps.activate;
    case 'end':
      return caps.end;
    case 'renew':
      return caps.renew;
    case 'delete':
      return caps.remove;
    default:
      return false;
  }
}

function PermitScreen({ permit }: { readonly permit: Permit }): JSX.Element {
  const mayEdit = useMayEditPermits();
  const caps = capabilities(permit.status, mayEdit);
  const typeQuery = usePermitTypeDefinition(permit.typeCode);
  const units = useUnitLabels(true);
  const [params, setParams] = useSearchParams();

  const requested = params.get(TabParam) ?? OverviewTabId;
  const airSchema = typeQuery.data === undefined ? null : airSchemaOf(typeQuery.data);
  const hasAir = airSchema !== null;
  const mayImport = mayEdit && permit.status !== PermitStatus.Expired;
  const airTables = airSchema === null ? null : airOwnTables(airSchema);
  // Until the type is read nobody knows which tables the emissions tab shows: no table tabs rather than tabs that disappear.
  const tables = typeQuery.isPending ? [] : airTables === null ? permit.tables : permit.tables.filter((table) => !airTables.has(table.code));
  const tab =
    tables.some((table) => table.code === requested) || (hasAir && requested === AirTabId) || requested === UsageTabId
      ? requested
      : OverviewTabId;
  const dialog = readLifecycleDialog(params.get(DialogParam));

  const update = (change: (next: URLSearchParams) => void): void => {
    const next = new URLSearchParams(params);
    change(next);
    setParams(next, { replace: true });
  };

  const selectTab = (value: string | null): void =>
    update((next) => {
      // The drawer and dialog belong to the tab; on another tab they must not stay in the URL.
      next.delete(PanelParam);
      next.delete(DialogParam);
      next.delete(UsagePeriodParam);
      if (value === null || value === OverviewTabId) next.delete(TabParam);
      else next.set(TabParam, value);
    });

  const open = (id: string): void => update((next) => next.set(DialogParam, id));
  const closeDialog = (): void => update((next) => next.delete(DialogParam));

  const hasTables = tables.length > 0;
  useEffect(() => {
    if (hasTables) preloadPart(loadTableTab);
  }, [hasTables]);

  const typeName = localName(permit.typeNameL10n) || permit.typeCode;
  const subtitle = permit.location === null || permit.location === '' ? typeName : `${typeName} · ${permit.location}`;

  return (
    <>
      <PermitEditorHead
        back={{ label: t('permits.back.permits'), href: PermitsPaths.permits }}
        title={permit.number}
        mono
        subtitle={subtitle}
        badge={<PermitStateBadge state={permit.status} />}
        progress={<PermitStateStepper state={permit.status} />}
        actions={<Actions caps={caps} open={open} importTo={hasAir && mayImport ? permit.id : null} />}
      />
      <Stack gap="md">
        {permit.status === PermitStatus.Expired && (
          <Banner tone="info" title={t('permits.page.banner.expiredTitle')} text={t('permits.page.banner.expiredText')} />
        )}
        <Tabs value={tab} onChange={selectTab} keepMounted={false}>
          <Tabs.List aria-label={t('permits.page.tabs.aria')} mb="md">
            <Tabs.Tab value={OverviewTabId}>{t('permits.page.tabs.overview')}</Tabs.Tab>
            {hasAir && <Tabs.Tab value={AirTabId}>{t('permits.page.tabs.air')}</Tabs.Tab>}
            {tables.map((table) => (
              <Tabs.Tab
                key={table.code}
                value={table.code}
                rightSection={
                  <Badge size="xs" variant="default" circle={false}>
                    {formatNumber(table.rowCount)}
                  </Badge>
                }
              >
                {localName(table.nameL10n) || table.code}
              </Tabs.Tab>
            ))}
            <Tabs.Tab value={UsageTabId}>{t('permits.page.tabs.usage')}</Tabs.Tab>
          </Tabs.List>
          {/* U-1 (audit 2026-11): the permit header draft lives in OverviewTab - the panel is not unmounted when switching tabs. */}
          <Tabs.Panel value={OverviewTabId} keepMounted>
            <OverviewTab permit={permit} caps={caps} onActivate={() => open('activate')} onRenew={() => open('renew')} />
          </Tabs.Panel>
          {hasAir && (
            <Tabs.Panel value={AirTabId}>
              <Suspense fallback={<Skeleton height={160} role="status" aria-label={t('common.loading')} />}>
                <AirLimitsTab permitId={permit.id} mayImport={mayImport} />
              </Suspense>
            </Tabs.Panel>
          )}
          {tables.map((table) => (
            <Tabs.Panel key={table.code} value={table.code}>
              {typeQuery.isError ? (
                <ErrorAlert error={typeQuery.error} onRetry={() => void typeQuery.refetch()} />
              ) : typeQuery.data === undefined ? (
                <Skeleton height={160} role="status" aria-label={t('common.loading')} />
              ) : (
                <Suspense fallback={<Skeleton height={160} role="status" aria-label={t('common.loading')} />}>
                  <TableTab permit={permit} table={table} type={typeQuery.data} units={units} caps={caps} />
                </Suspense>
              )}
            </Tabs.Panel>
          ))}
          <Tabs.Panel value={UsageTabId}>
            <Suspense fallback={<Skeleton height={160} role="status" aria-label={t('common.loading')} />}>
              <PermitUsageTab permitId={permit.id} />
            </Suspense>
          </Tabs.Panel>
        </Tabs>
      </Stack>
      {dialog !== null && allowedDialog(dialog, caps) && (
        <Suspense fallback={<Skeleton height={80} role="status" aria-label={t('common.loading')} />}>
          <LifecycleDialogs permit={permit} dialog={dialog} onClose={closeDialog} />
        </Suspense>
      )}
    </>
  );
}

/**
 * One permit (`/admin/permits/:id`; mockup `PERMIT_SCREEN`): a header with state and lifecycle actions, tabs
 * Overview | one tab per table of the type. Data - `GET /permits/{id}` and the type definition; table rows are read and
 * written by the existing `registries/{PRM_…}` (PM-04).
 */
export function PermitPage(): JSX.Element {
  const { id } = useParams();
  const permitId = Number(id);

  // ⛔ `/admin/permits/abc`: the identifier is a positive integer, otherwise it is "not found", not an eternal skeleton (a request with
  // `NaN` in the path is not sent).
  return Number.isInteger(permitId) && permitId > 0 ? <PermitById id={id ?? ''} permitId={permitId} /> : <NotFoundPage />;
}

function PermitById({ id, permitId }: { readonly id: string; readonly permitId: number }): JSX.Element {
  const query = usePermit(permitId);

  return (
    <>
      {query.data === undefined && (
        <PermitEditorHead back={{ label: t('permits.back.permits'), href: PermitsPaths.permits }} title={id} mono />
      )}
      <AsyncBoundary<Permit>
        isPending={query.isPending}
        error={query.error}
        data={query.data}
        skeleton="form"
        onRetry={() => void query.refetch()}
      >
        {(permit) => <PermitScreen permit={permit} />}
      </AsyncBoundary>
    </>
  );
}
