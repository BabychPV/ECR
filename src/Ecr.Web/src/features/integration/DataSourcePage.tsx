import { Suspense, useState, type JSX } from 'react';
import { ActionIcon, Button, Loader, Menu } from '@mantine/core';
import type { SourceEntityStatus } from '@/api/types';
import { EcrApiError } from '@/api/client';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { AddSourceEntityModal } from './AddSourceEntityModal';
import { connectionTabs, type ConnectionTab } from './connectionPageModel';
import { credentialsStateKeyOf } from './credentialsState';
import { testDataSource, type DataSource } from './dataSourceApi';
import { dataSourceName } from './dataSourceName';
import { ElementIdsModal } from './ElementIdsModal';
import { DataSourceFormModal, DataSourceScheduleTab, SourceEventsTab } from './lazyDataSourceForm';
import { LazyPiSourceWizard, supportsPiWizard } from './piWizard/LazyPiSourceWizard';
import { ReclassifyEntitiesModal } from './ReclassifyEntitiesModal';
import { SourceDeleteDialog } from './SourceDeleteDialog';
import { NotAppliedPane, RunsPane } from './sourcesPage/lazyPanes';
import { transportLabel, type ReadListContext } from './sourcesPage/model';
import { MoreGlyph, Notice, PaneHeading, Tag } from './sourcesPage/parts';
import { PaneTabs } from './sourcesPage/PaneTabs';
import { ReadsPane } from './sourcesPage/ReadsPane';
import { ReadsState } from './sourcesPage/ReadsState';
import type { ReadsQuery } from './sourcesPage/ReadsState';
import { runSourceTest, useSourceTestRunning } from './sourceTest';

/** The connection name is in `dataSourceName.ts` (`D-132`); re-exported so existing imports and tests do not change. */
export { dataSourceName };

/**
 * `409 dataSourceChanged` → the current row version from the refusal body; `null` — the refusal
 * is not about the version (or the server did not name a version).
 *
 * ⚠ Here, not in the form: the form is a separate lazy chunk and imports from here itself.
 */
export function freshVersionOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return null;
  if (error.problem.extensions2?.['messageKey'] !== 'err.ECR-JOB-0409.dataSourceChanged') return null;

  const rowVersion = error.problem.extensions2['rowVersion'];

  return typeof rowVersion === 'string' && rowVersion.length > 0 ? rowVersion : null;
}

/**
 * "label → value" pairs of the Connection tab.
 *
 * ⛔ There is no secret field and will not be: the server does not return it, and the secret store
 * was removed by a human decision (Q15-06, service account). `hasSecret`
 * is only a flag, and only when `true`: `false` is the norm for a service
 * account, not "a setting is missing", and a "no secret" row would read as
 * a warning that does not exist (`D15-06`).
 *
 * ⚠ `null` in `secondaryEndpoint`/`catalog` gives no row: `KeyValue` itself
 * does not draw a pair without a value.
 */
function connectionItems(source: DataSource): KeyValueItem[] {
  return [
    { label: t('sources.transport'), value: transportLabel(source.transport) },
    { label: t('sources.endpoint'), value: source.endpoint, mono: true },
    { label: t('sources.secondaryEndpoint'), value: source.secondaryEndpoint, mono: true },
    { label: t('sources.catalog'), value: source.catalog, mono: true },
    // For PiWebApi the server returns `Windows` without a login — an "Authentication" row says little, so only for SQL transports.
    ...(source.transport === 'PiWebApi'
      ? []
      : [
          { label: t('sources.authMode'), value: t(source.authMode === 'UserPassword' ? 'sources.authMode.UserPassword' : 'sources.authMode.Windows') },
          { label: t('sources.userName'), value: source.userName, mono: true },
          { label: t('sources.password'), value: source.hasPassword ? t('sources.passwordSet') : null },
        ]),
    { label: t('sources.maxParallel'), value: formatNumber(source.maxParallel) },
    { label: t('sources.entities'), value: formatNumber(source.sourceEntities) },
    { label: t('sources.schedules'), value: formatNumber(source.collectionSchedules) },
    { label: t('sources.hasSecret'), value: source.hasSecret ? t('sources.hasSecretYes') : null },
  ];
}

/** Tab label by its key. */
function tabLabel(tab: ConnectionTab): string {
  switch (tab) {
    case 'entities':
      return t('sources.page.whatIsRead');
    case 'runs':
      return t('sources.page.history');
    case 'notApplied':
      return t('sources.page.notApplied');
    case 'connection':
      return t('sources.connection');
    case 'schedule':
      return t('sources.tabSchedule');
    case 'events':
      return t('sourceEvents.tab');
  }
}

type Dialog = 'edit' | 'delete' | 'add' | 'wizard' | 'reclassify' | 'elementIds';

/**
 * One connection (F294, mock-up `sources-2812`): what is read from it, its history, schedule, events and settings. The address is the one
 * it always had, `?panel=<code>`; the tab is in `?tab=`.
 *
 * ⛔ The multi-step "Check configuration" of the layout is not here: the server does not return those steps.
 */
export function DataSourcePage({
  source,
  reads,
  context,
  mayCollect,
  collectingId,
  onCollect,
  onOpenItem,
  onDeleted,
}: {
  readonly source: DataSource;
  /** All items, as the page has them; the connection takes its own. */
  readonly reads: ReadsQuery;
  readonly context: ReadListContext;
  readonly mayCollect: boolean;
  readonly collectingId: number | null;
  readonly onCollect: (id: number) => void;
  /** The wizard has made an item: its page. */
  readonly onOpenItem: (id: number) => void;
  readonly onDeleted: () => void;
}): JSX.Element {
  const session = useSession();
  // ⛔ `Integration.Manage`: items and events are read with this right; changes - only outside simulation (L9-18: the server rejects EVERY
  // non-GET, and `can()` sees the rights of the TARGET).
  const canView = can(session.data, 'Integration.Manage');
  const simulated = session.data?.isSimulation === true;
  const canManage = canView && !simulated;
  // ⛔ `Integration.EditSchedule`: the server requires it also for the schedule LIST, so without it there is NO "Schedule" tab.
  const canSchedule = can(session.data, 'Integration.EditSchedule');
  const canEditSchedule = canSchedule && !simulated;

  const own: readonly SourceEntityStatus[] = (reads.data ?? []).filter((entity) => entity.dataSourceId === source.id);
  // ⛔ The check - without a dialog (source-test-hang): the "running" state is in the `sourceTest` module, not here, so a closed page loses
  // neither the request nor the notification with the result. The button waits only for THIS connection.
  const testing = useSourceTestRunning(source.code);
  const testLoading = usePendingLoading(testing);
  const [dialog, setDialog] = useState<Dialog | null>(null);
  const close = (): void => setDialog(null);
  const piWizard = supportsPiWizard(source.transport);
  const endpoint = source.catalog === null ? source.endpoint : `${source.endpoint} · ${source.catalog}`;

  const render = (tab: ConnectionTab): JSX.Element => {
    const scope = { connection: { id: source.id, code: source.code }, entityId: null };
    switch (tab) {
      case 'entities':
        return (
          <ReadsState
            query={reads}
            empty={own.length === 0}
            emptyTitle={t('sources.page.connectionEmpty')}
            emptyHint={t('sources.page.connectionEmptyHint')}
          >
            <ReadsPane
              rows={own}
              source={source}
              context={context}
              canSchedule={canSchedule}
              setup={canManage ? 'edit' : 'view'}
              mayCollect={mayCollect}
              collectingId={collectingId}
              onCollect={onCollect}
            />
          </ReadsState>
        );
      case 'runs':
        return <RunsPane scope={scope} />;
      case 'notApplied':
        return <NotAppliedPane scope={scope} />;
      case 'connection':
        return (
          <div style={{ maxWidth: 760 }}>
            <KeyValue items={connectionItems(source)} />
          </div>
        );
      case 'schedule':
        return (
          <Suspense fallback={<Loader size="sm" />}>
            <DataSourceScheduleTab source={source} readOnly={!canEditSchedule} />
          </Suspense>
        );
      case 'events':
        return (
          <Suspense fallback={<Loader size="sm" />}>
            <SourceEventsTab source={source} canManage={canManage} canEditSchedule={canEditSchedule} />
          </Suspense>
        );
    }
  };

  return (
    <section data-panel={source.code} data-connection-page={source.code}>
      <div className="ecr-src-head">
        <div className="ecr-src-head-text">
          <div className="ecr-src-title">
            <PaneHeading>{dataSourceName(source)}</PaneHeading>
            <span className="ecr-src-endpoint">{source.code}</span>
            <Tag>{transportLabel(source.transport)}</Tag>
            {source.isActive ? <Tag>{t('sources.active')}</Tag> : <Tag tone="muted">{t('sources.inactive')}</Tag>}
            {source.credentialsState === 'Rejected' && <Tag tone="danger">{t('sources.credentialsRejectedBadge')}</Tag>}
            {source.credentialsState === 'Unreadable' && <Tag tone="danger">{t('sources.credentialsUnreadableBadge')}</Tag>}
          </div>
          <div className="ecr-src-endpoint" title={endpoint} data-connection-endpoint="">
            {endpoint}
          </div>
        </div>

        {canManage && (
          <div className="ecr-src-actions">
            <Button
              variant="default"
              disabled={testing}
              loading={testLoading}
              onClick={() => {
                void runSourceTest({
                  code: source.code,
                  name: dataSourceName(source),
                  request: (signal) => testDataSource(source.id, signal),
                  onEnterPassword: () => setDialog('edit'),
                });
              }}
              data-test-connection=""
            >
              {t('sources.testConnection')}
            </Button>
            <Button variant="default" onClick={() => setDialog('edit')} data-edit-connection="">
              {t('sources.editConnection')}
            </Button>
            {piWizard ? (
              <Button onClick={() => setDialog('wizard')} data-add-pi-data={source.code}>
                {t('piWizard.addPiData')}
              </Button>
            ) : (
              <Button onClick={() => setDialog('add')} data-add-entity-open="">
                {t('sources.addEntity')}
              </Button>
            )}
            <Menu position="bottom-end" withinPortal returnFocus>
              <Menu.Target>
                <ActionIcon variant="default" aria-label={t('sources.page.moreActions')} data-connection-more="">
                  <MoreGlyph />
                </ActionIcon>
              </Menu.Target>
              <Menu.Dropdown>
                {own.length > 0 && (
                  <>
                    <Menu.Item onClick={() => setDialog('reclassify')} title={t('piflow.reclassifyHint')} data-reclassify-open="">
                      {t('piflow.reclassifyButton')}
                    </Menu.Item>
                    <Menu.Item onClick={() => setDialog('elementIds')} title={t('piflow.elementIdsHint')} data-element-ids-open="">
                      {t('sources.page.findElementIds')}
                    </Menu.Item>
                  </>
                )}
                <Menu.Item color="statusError" onClick={() => setDialog('delete')} data-delete-connection="">
                  {`${t('sources.deleteConnection')}…`}
                </Menu.Item>
              </Menu.Dropdown>
            </Menu>
          </div>
        )}
      </div>

      {/* L9-18: under simulation the server rejects every change - the buttons are hidden, the reason is visible. */}
      {canView && simulated && <Notice data-sources-simulation-read-only="">{t('deny.SimulationReadOnly')}</Notice>}

      {credentialsStateKeyOf(source) !== null && (
        <Notice
          tone="danger"
          data-credentials-state={source.credentialsState}
          action={
            canManage ? (
              <Button variant="default" size="xs" onClick={() => setDialog('edit')} data-enter-password="">
                {t('sources.changePassword')}
              </Button>
            ) : undefined
          }
        >
          {t(source.credentialsState === 'Rejected' ? 'sources.credentialsRejected' : 'sources.credentialsUnreadable')}
        </Notice>
      )}

      <PaneTabs
        label={dataSourceName(source)}
        tabs={connectionTabs({ canView, canSchedule }).map((tab) => ({
          value: tab,
          label: tabLabel(tab),
          count: tab === 'entities' && reads.data !== undefined ? own.length : null,
          render: () => render(tab),
        }))}
      />

      {canManage && dialog === 'edit' && (
        <Suspense fallback={null}>
          <DataSourceFormModal opened source={source} onClose={close} />
        </Suspense>
      )}
      {canManage && dialog === 'delete' && (
        <SourceDeleteDialog
          kind="DataSource"
          id={source.id}
          name={source.code}
          opened
          onClose={close}
          onDeleted={onDeleted}
          onDeactivate={() => setDialog('edit')}
        />
      )}
      {canManage && !piWizard && (
        <AddSourceEntityModal
          dataSourceId={source.id}
          sourceName={source.code}
          existing={own}
          opened={dialog === 'add'}
          onClose={close}
        />
      )}
      {canManage && dialog === 'wizard' && (
        <LazyPiSourceWizard
          dataSourceId={source.id}
          dataSourceCode={source.code}
          existing={own}
          onClose={close}
          onCreated={onOpenItem}
        />
      )}
      {canManage && dialog === 'reclassify' && <ReclassifyEntitiesModal dataSourceId={source.id} onClose={close} />}
      {canManage && dialog === 'elementIds' && <ElementIdsModal dataSourceId={source.id} onClose={close} />}
    </section>
  );
}
