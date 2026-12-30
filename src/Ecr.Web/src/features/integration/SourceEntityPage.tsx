import { Suspense, useMemo, useState, type JSX, type ReactNode } from 'react';
import { ActionIcon, Anchor, Box, Button, Loader, Menu, Skeleton } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { useLegacyConvertModal } from '@/features/piBinding/useLegacyConvertModal';
import { fetchPiEventMaps, piEventMapsKey } from '@/features/piData/eventsApi';
import { presetWindow } from '@/features/piData/rangePresets';
import { formatCount, formatDateTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { lazyPart } from '@/shared/ui/lazyPart';
import { collectionRunErrorText, isRecordedText } from './collectionRunMessage';
import { KeyAttributeModal, KeyedKinds } from './KeyAttributeModal';
import type { CollectionSchedule } from './scheduleApi';
import { SourceDeleteDialog } from './SourceDeleteDialog';
import type { SourceDeletionKind } from './sourceDeletionApi';
import { SourceEntitiesQueryKey } from './sourceEntityApi';
import { SourceEntityActiveToggle } from './SourceEntityActiveToggle';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';
import { NotAppliedPane, RunsPane } from './sourcesPage/lazyPanes';
import {
  connectionNameOf,
  daysSince,
  gapReadFrom,
  lastReadFailed,
  LongReadDays,
  readerOf,
  scheduleText,
  writesTo,
  type ReadListContext,
} from './sourcesPage/model';
import { MoreGlyph, Notice, PaneHeading, Tag } from './sourcesPage/parts';
import { PaneTabs, type PaneTab } from './sourcesPage/PaneTabs';
import { AllHref, connectionHref } from './sourcesPage/place';
import { gapDay, kindText, ReadNowButton } from './sourcesPage/ReadCells';
import { KeyAttributeCell, MissingPolicyCell, RegistryCell, useBindRegistry, useRegistries, useRegistryOptions } from './sourcesPage/SetupCells';

/**
 * Entity events - the same panel as on the "PI data" page (stored events + the state of the link to rows). ⚠ Not `source-events`: that list
 * refuses a disabled entity (`404 sourceEntity`), while this page also opens for a disabled one. A separate lazy chunk (`D-132`).
 */
const PiEventsPanel = lazyPart(() => import('@/features/piData/PiEventsPanel'));
const ScheduleForm = lazyPart(async () => ({ default: (await import('./CollectionScheduleTab')).CollectionScheduleTab }));

/**
 * One item that is read (F294, mock-up `sources-2812`; address `?entity=<id>`): where its values go, why the last read failed, and what was
 * read, what was not applied and how it is set up.
 */
export function SourceEntityPage({
  entity,
  context,
  canManage,
  canSchedule,
  mayCollect,
  collecting,
  onCollect,
  onDeleted,
}: {
  readonly entity: SourceEntityStatus;
  readonly context: ReadListContext;
  /** The right to change, outside simulation. */
  readonly canManage: boolean;
  readonly canSchedule: boolean;
  readonly mayCollect: boolean;
  readonly collecting: boolean;
  /** `from` - the start of a gap; without it the usual window is read. */
  readonly onCollect: (id: number, from?: string) => void;
  readonly onDeleted: () => void;
}): JSX.Element {
  const session = useSession();
  // The event window - the last 30 days (like the default "PI data" range); fixed for the time the page is shown.
  const eventsWindow = useMemo(() => presetWindow('30d', new Date()), []);
  // ✎ fx-live-b87-meds AC-1: "Events" - only when the item has event mappings. The same query and cache key as in the "Events" panel.
  const eventMaps = useQuery({
    queryKey: piEventMapsKey(entity.id, eventsWindow),
    queryFn: () => fetchPiEventMaps(entity.id, eventsWindow),
    // An item of a calculation or a registry has no such tab, whatever the answer.
    enabled: writesTo(entity).kind === 'None',
  });
  // ✎ D-603 step 10: "Switch to binding…" - this item's mappings to one cell become cell bindings to PI.
  const legacy = useLegacyConvertModal();
  const queryClient = useQueryClient();
  const [keying, setKeying] = useState(false);
  const [deleting, setDeleting] = useState<{ kind: SourceDeletionKind; id: number; name: string } | null>(null);

  const label = sourceEntityLabel(entity);
  const kind = sourceEntityKind(entity);
  const target = writesTo(entity);
  const schedule = context.schedules.get(entity.id);
  // ⛔ Human (Live): event mappings write into a document table, while an item of a calculation or a registry has none - "Events" is not there.
  const showEvents = target.kind === 'None' && (eventMaps.data?.maps.length ?? 0) > 0;
  // A stream is deleted only by whoever manages it (the server also requires this right).
  const stream =
    canManage && target.kind === 'Calculation' && entity.target?.id != null && can(session.data, 'Calculation.ManageSourceBinding')
      ? { id: entity.target.id, code: entity.target.code ?? '' }
      : null;
  const scope = {
    connection: { id: entity.dataSourceId, code: entity.dataSourceCode },
    entityId: entity.id,
  };

  const tabs: PaneTab[] = [
    ...(showEvents
      ? [
          {
            value: 'events',
            label: t('sources.entityPage.tabEvents'),
            render: () => (
              <div data-source-entity-events="">
                <Suspense fallback={<Skeleton h={320} />}>
                  <PiEventsPanel entityId={entity.id} window={eventsWindow} />
                </Suspense>
              </div>
            ),
          },
        ]
      : []),
    { value: 'runs', label: t('sources.page.history'), render: () => <RunsPane scope={scope} /> },
    { value: 'notApplied', label: t('sources.page.notApplied'), render: () => <NotAppliedPane scope={scope} /> },
    {
      value: 'setup',
      label: t('sources.page.columnsSetup'),
      render: () => <Setup entity={entity} schedule={schedule} context={context} canManage={canManage} canSchedule={canSchedule} />,
    },
  ];

  return (
    <section data-source-entity-page={entity.code}>
      <nav className="ecr-src-crumbs" aria-label={t('sources.page.path')}>
        <Anchor component={Link} to={AllHref} size="sm" data-source-entity-back="">
          {t('sources.page.all')}
        </Anchor>
        <span aria-hidden="true">{' › '}</span>
        <Anchor component={Link} to={connectionHref(entity.dataSourceCode)} size="sm" data-source-entity-connection="">
          {connectionNameOf(entity, context.connectionNames)}
        </Anchor>
      </nav>

      <div className="ecr-src-head">
        <div className="ecr-src-head-text">
          <div className="ecr-src-title">
            <PaneHeading>{label}</PaneHeading>
            <span className="ecr-src-muted">{kindText(entity)}</span>
            {!entity.isActive && (
              <span data-entity-inactive={entity.code}>
                <Tag tone="muted">{t('sources.inactive')}</Tag>
              </span>
            )}
          </div>
          {label !== entity.code && (
            <div className="ecr-src-endpoint" title={entity.code}>
              {entity.code}
            </div>
          )}
        </div>
        <div className="ecr-src-actions">
          {canManage && (
            <SourceEntityActiveToggle
              entity={entity}
              calcLabel={target.kind === 'Calculation' ? (target.label ?? t('sources.cards.writesCalc')) : null}
              compact={false}
            />
          )}
          {mayCollect && <ReadNowButton entity={entity} loading={collecting} onRead={onCollect} primary />}
          <Menu position="bottom-end" withinPortal returnFocus>
            <Menu.Target>
              <ActionIcon variant="default" aria-label={t('sources.page.moreActions')} data-source-entity-more="">
                <MoreGlyph />
              </ActionIcon>
            </Menu.Target>
            <Menu.Dropdown>
              {canManage && kind !== null && KeyedKinds.has(kind) && (
                <Menu.Item onClick={() => setKeying(true)} data-source-entity-key="">
                  {t('sources.page.changeKey')}
                </Menu.Item>
              )}
              {canManage && (
                <Menu.Item onClick={() => legacy.open({ scope: { sourceEntityId: entity.id } })} data-source-entity-convert-legacy="">
                  {t('piBinding.legacy.open')}
                </Menu.Item>
              )}
              <Menu.Item component={Link} to={`/admin/pi-data?entity=${String(entity.id)}`} data-source-entity-pi-data="">
                {t('sources.entityPage.openPiData')}
              </Menu.Item>
              {stream !== null && (
                <Menu.Item
                  color="statusError"
                  onClick={() => setDeleting({ kind: 'CalcSubject', id: stream.id, name: stream.code })}
                  data-stream-delete={stream.code}
                >
                  {`${t('sources.delete.streamAction', { code: stream.code })}…`}
                </Menu.Item>
              )}
              {canManage && (
                <Menu.Item
                  color="statusError"
                  onClick={() => setDeleting({ kind: 'SourceEntity', id: entity.id, name: entity.code })}
                  data-entity-delete={entity.code}
                >
                  {t('sources.page.deleteItem')}
                </Menu.Item>
              )}
            </Menu.Dropdown>
          </Menu>
        </div>
      </div>

      <Flow entity={entity} context={context} schedule={canSchedule ? scheduleText(schedule) : null} />
      <Problem entity={entity} mayCollect={mayCollect} collecting={collecting} onCollect={onCollect} />

      {/* "Events" is the first tab where it exists, so the tabs wait for the answer and do not jump. */}
      {target.kind === 'None' && eventMaps.isPending ? <Skeleton h={240} mt="sm" /> : <PaneTabs label={label} tabs={tabs} />}

      {legacy.modal}
      {keying && (
        <KeyAttributeModal
          entityId={entity.id}
          entityLabel={label}
          current={entity.keyAttribute ?? null}
          onClose={() => setKeying(false)}
          onSaved={() => void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey })}
        />
      )}
      {deleting !== null && (
        <SourceDeleteDialog
          key={`${deleting.kind}:${String(deleting.id)}`}
          kind={deleting.kind}
          id={deleting.id}
          name={deleting.name}
          opened
          onClose={() => setDeleting(null)}
          onDeleted={() => {
            // Without its stream the item stays, and so does its page.
            if (deleting.kind === 'SourceEntity') onDeleted();
          }}
        />
      )}
    </section>
  );
}

/** PI → key → calculation or registry → methodology, and the schedule beside it. */
function Flow({
  entity,
  context,
  schedule,
}: {
  readonly entity: SourceEntityStatus;
  readonly context: ReadListContext;
  /** `null` - no right to schedules. */
  readonly schedule: string | null;
}): JSX.Element {
  const kind = sourceEntityKind(entity);
  const target = writesTo(entity);
  const isPi = entity.transport !== 'Sql';
  const link = (label: string, href: string | null): ReactNode =>
    href === null ? (
      label
    ) : (
      <Anchor component={Link} to={href} size="sm">
        {label}
      </Anchor>
    );

  return (
    <ul className="ecr-src-flow" aria-label={t('sources.page.flowLabel')} data-source-entity-chain="">
      <li data-chain-node="source">
        <div>
          <span className="ecr-src-two">{isPi ? t('sources.entityPage.chainPi') : t('sources.connection')}</span>
          {connectionNameOf(entity, context.connectionNames)}
        </div>
      </li>
      <li data-chain-node="key">
        <div>
          <span className="ecr-src-two">{t('sources.entityPage.chainKey')}</span>
          {entity.keyAttribute ?? t('piflow.keyAttributeByPiId')}
          {(kind === 'TemplateView' || kind === 'EventTemplate') && (
            <span className="ecr-src-two">{t('sources.entityPage.monthByStart')}</span>
          )}
        </div>
      </li>
      <li data-chain-node="target">
        <div>
          <span className="ecr-src-two">
            {target.kind === 'Calculation'
              ? t('sources.cards.writesCalc')
              : target.kind === 'Registry'
                ? t('sources.cards.writesRegistry')
                : t('sources.cards.colWritesTo')}
          </span>
          {target.kind === 'None' ? t('sources.cards.writesNothing') : link(target.label ?? t('sources.page.hiddenTarget'), target.href)}
        </div>
      </li>
      {target.methodology !== null && (
        <li data-chain-node="methodology">
          <div>
            <span className="ecr-src-two">{t('sources.entityPage.chainMethodology')}</span>
            {link(target.methodology, target.methodologyHref)}
          </div>
        </li>
      )}
      {schedule !== null && (
        <li data-aside="" data-chain-node="schedule">
          <div>
            <span className="ecr-src-two">{t('sources.cards.colSchedule')}</span>
            {schedule}
          </div>
        </li>
      )}
    </ul>
  );
}

/** Why the last read failed, since when nothing is read, and the button that reads from there. */
function Problem({
  entity,
  mayCollect,
  collecting,
  onCollect,
}: {
  readonly entity: SourceEntityStatus;
  readonly mayCollect: boolean;
  readonly collecting: boolean;
  readonly onCollect: (id: number, from?: string) => void;
}): JSX.Element | null {
  const [asking, setAsking] = useState(false);
  const failed = entity.isActive && lastReadFailed(entity);
  const gap = entity.isActive ? entity.oldestGap : null;
  if (!failed && gap === null) return null;

  const from = gapReadFrom(entity);
  const over = entity.gapOverDays ?? null;
  // The question names the same number as the button.
  const days = from === null ? 0 : (over ?? daysSince(from, new Date()));
  const reason = failed ? (entity.lastRun?.errorMessage ?? null) : null;

  return (
    <>
      <Notice
        {...(failed ? { tone: 'danger' as const } : {})}
        data-source-entity-problem={failed ? 'failed' : entity.removalBlocked === true ? 'removal' : 'gap'}
        action={
          // A calculation is read for the months of its projects, not from a date: "Read now" at the top is its button.
          mayCollect && from !== null && readerOf(entity)?.kind === 'Collection' ? (
            <Button
              size="xs"
              variant="default"
              loading={collecting}
              onClick={() => (days > LongReadDays ? setAsking(true) : onCollect(entity.id, from))}
              data-read-from={from}
            >
              {over === null
                ? t('sources.page.readFrom', { date: gapDay(from) })
                : formatCount(over, 'sources.page.readLastDays')}
            </Button>
          ) : undefined
        }
      >
        {failed && <strong>{t('sources.page.lastFailed')}</strong>}
        {reason !== null &&
          (isRecordedText(reason) ? (
            <span data-last-error="recorded">
              {` ${t('sources.page.recordedText')} `}
              <q>{reason}</q>
            </span>
          ) : (
            <span data-last-error="">{` ${collectionRunErrorText(reason)}`}</span>
          ))}
        {gap !== null && (
          <span>
            {failed ? ' ' : ''}
            {entity.removalBlocked === true
              ? t('sources.page.removalBlockedText')
              : over === null
                ? t('sources.page.nothingSince', { at: formatDateTime(gap) })
                : formatCount(over, 'sources.page.nothingFor')}
            {entity.scheduleOff === true && <span data-schedule-off="">{` ${t('sources.page.scheduleOffText')}`}</span>}
          </span>
        )}
      </Notice>
      <ConfirmModal
        opened={asking}
        title={t('sources.page.longTitle', { item: sourceEntityLabel(entity) })}
        text={formatCount(days, 'sources.page.longText')}
        verb={t('sources.page.longVerb')}
        danger={false}
        isPending={collecting}
        onConfirm={() => {
          setAsking(false);
          if (from !== null) onCollect(entity.id, from);
        }}
        onClose={() => setAsking(false)}
      />
    </>
  );
}

/** How the item is set up; the same controls as in the setup table of its connection. */
function Setup({
  entity,
  schedule,
  context,
  canManage,
  canSchedule,
}: {
  readonly entity: SourceEntityStatus;
  readonly schedule: CollectionSchedule | undefined;
  readonly context: ReadListContext;
  readonly canManage: boolean;
  readonly canSchedule: boolean;
}): JSX.Element {
  const session = useSession();
  const registries = useRegistries(canManage);
  const options = useRegistryOptions(registries.data);
  const bind = useBindRegistry();
  const [scheduling, setScheduling] = useState(false);
  const target = writesTo(entity);
  const mayChangeSchedule = canSchedule && session.data?.isSimulation !== true;
  const after = schedule?.dependsOnScheduleId == null ? null : [...context.schedules.values()].find((row) => row.id === schedule.dependsOnScheduleId);

  return (
    <div data-source-entity-setup="">
      {registries.isError && <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />}
      {bind.error !== null && <ErrorAlert error={bind.error} />}
      <dl className="ecr-src-kv">
        <dt>{t('piflow.keyAttribute')}</dt>
        <dd>
          <KeyAttributeCell entity={entity} readOnly={!canManage} />
        </dd>
        <dt>{t('piflow.colRegistry')}</dt>
        <dd>
          {canManage ? (
            <RegistryCell entity={entity} options={options} disabled={!registries.isSuccess} bind={bind} />
          ) : entity.registryDefId == null ? (
            t('sources.registryNone')
          ) : (
            // A calculation may stand before the registry in "Writes to"; then only the fact of the binding is known here.
            (target.kind === 'Registry' && target.label) || t('sources.cards.writesRegistry')
          )}
        </dd>
        <dt>{t('piflow.colMissing')}</dt>
        <dd>
          <MissingPolicyCell entity={entity} readOnly={!canManage} />
        </dd>
        {canSchedule && (
          <>
            <dt>{t('sources.cards.colSchedule')}</dt>
            <dd>
              {scheduleText(schedule)}
              {mayChangeSchedule && (
                <Button
                  size="xs"
                  variant="default"
                  aria-expanded={scheduling}
                  onClick={() => setScheduling(!scheduling)}
                  data-item-schedule-change=""
                >
                  {t('sources.page.change')}
                </Button>
              )}
            </dd>
            <dt>{t('sources.page.runsAfter')}</dt>
            <dd>
              {schedule?.dependsOnScheduleId == null
                ? '—'
                : (after?.sourceEntityName ?? after?.sourceEntityCode ?? `#${String(schedule.dependsOnScheduleId)}`)}
            </dd>
            <dt>{t('sources.page.readsBack')}</dt>
            <dd>{schedule === undefined ? '—' : formatCount(schedule.lookbackDays, 'sources.page.days')}</dd>
          </>
        )}
      </dl>
      {scheduling && (
        <Box maw={760} mt="md">
          <Suspense fallback={<Loader size="sm" />}>
            <ScheduleForm sourceEntityId={entity.id} dataSource={entity.dataSourceCode} />
          </Suspense>
        </Box>
      )}
    </div>
  );
}
