import type { JSX } from 'react';
import { Anchor, Button } from '@mantine/core';
import { Link } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { catalogKindLabel } from '@/features/mapping/piafCatalogApi';
import { formatCount, formatDate, formatDateTime, formatTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { Hint } from '@/shared/ui/Hint';
import { Timestamp } from '@/shared/ui/Timestamp';
import { runStateLabel } from '../CollectionRunStateBadge';
import { sourceEntityKind } from '../sourceEntityKind';
import { readerOf, writesTo } from './model';
import { Tag } from './parts';

/** What one item says about itself: the same words in the list, on its page and in the setup. */

/** Kind of the item in the source; from an SQL database only tables and views are read. */
export function kindText(entity: SourceEntityStatus): string {
  if (entity.transport === 'Sql') return t('sources.page.kindTable');
  const kind = sourceEntityKind(entity);

  return kind === null ? '' : catalogKindLabel(kind);
}

export function WritesToText({ entity }: { readonly entity: SourceEntityStatus }): JSX.Element {
  const target = writesTo(entity);
  if (target.kind === 'None') return <span className="ecr-src-muted">{t('sources.cards.writesNothing')}</span>;
  const what = target.kind === 'Calculation' ? t('sources.cards.writesCalc') : t('sources.cards.writesRegistry');
  // Without the right to see the calculation or the registry the server names only its kind.
  if (target.label === null) return <span>{what}</span>;

  return (
    <>
      {target.href === null ? (
        <span className="ecr-src-wrap">{target.label}</span>
      ) : (
        <Anchor component={Link} to={target.href} size="sm" className="ecr-src-wrap" data-writes-open={target.label}>
          {target.label}
        </Anchor>
      )}
      <span className="ecr-src-two">
        {target.methodology === null ? what : `${what}, ${t('sources.cards.methodology', { code: target.methodology })}`}
      </span>
    </>
  );
}

export function LastReadText({ entity }: { readonly entity: SourceEntityStatus }): JSX.Element {
  const run = entity.lastRun;
  if (run === null) {
    // F359: read by the synchronisation of events, of a registry or of a stream: it has a moment and no run with a state.
    if (entity.readElsewhereAt != null) {
      return (
        <span data-last-read={entity.readElsewhereFailed === true ? 'elsewhere-failed' : 'elsewhere'}>
          <span className="ecr-src-nowrap">
            <Timestamp value={entity.readElsewhereAt} />
          </span>
          {entity.readElsewhereFailed === true && (
            // F369: this is the time of a try, not of a read.
            <span className="ecr-src-two">
              <span className="ecr-src-danger">{t('sources.page.lastFailed')}</span>
            </span>
          )}
        </span>
      );
    }
    return entity.isActive ? <Tag tone="warning">{t('sources.cards.notReadYet')}</Tag> : <span className="ecr-src-muted">{t('sources.never')}</span>;
  }
  const state = runStateLabel(run.status);
  const points = formatCount(run.pointsRetrieved, 'sources.page.points');
  const tone = run.status === 'Failed' ? 'ecr-src-danger' : run.status === 'Degraded' ? 'ecr-src-warning' : undefined;

  return (
    <span data-last-read={run.status}>
      <span className="ecr-src-nowrap">
        <Timestamp value={run.finishedAt} fallback={state} />
      </span>
      {run.status === 'Succeeded' && run.pointsRetrieved === 0 ? (
        // The source answered and gave nothing: a success that a person should look at.
        <span className="ecr-src-two ecr-src-nowrap">
          <span className="ecr-src-warning" data-no-points="">{`${state}, ${points}`}</span>
        </span>
      ) : (
        <span className="ecr-src-two ecr-src-nowrap">
          <span className={tone}>{state}</span>
          {run.finishedAt === null ? null : `, ${points}`}
        </span>
      )}
    </span>
  );
}

const DayOptions: Intl.DateTimeFormatOptions = { day: 'numeric', month: 'short' };

/** "Dec 26": the look-back is 45 days, so the year is only in the hint. */
export const gapDay = (gap: string): string => formatDate(gap, DayOptions);

/** Since when nothing is read. */
export function GapText({ entity }: { readonly entity: SourceEntityStatus }): JSX.Element {
  const gap = entity.oldestGap;
  // An inactive item is not collected: its gap is no defect (as in Health).
  if (gap === null || !entity.isActive) return <span className="ecr-src-muted">—</span>;
  if (entity.removalBlocked === true) {
    return (
      <span className="ecr-src-warning" title={formatDateTime(gap)} data-gap="removal">
        {t('sources.page.removalBlocked')}
      </span>
    );
  }
  const off = entity.scheduleOff === true ? <span className="ecr-src-two" data-schedule-off="">{t('sources.page.scheduleOff')}</span> : null;
  if (entity.gapOverDays != null) {
    return (
      <span data-gap="over">
        <span className="ecr-src-warning ecr-src-nowrap">{formatCount(entity.gapOverDays, 'sources.page.gapOverDays')}</span>
        {off}
      </span>
    );
  }

  return (
    <time dateTime={gap} title={formatDateTime(gap)} data-gap="since">
      <span className="ecr-src-warning ecr-src-nowrap">{t('sources.page.gapSince', { date: gapDay(gap) })}</span>
      {off ?? <span className="ecr-src-two">{formatTime(gap)}</span>}
    </time>
  );
}

/**
 * "Read now"; an inactive item is not collected, and a calculation is started only by who may change its data source - the button stays with
 * the reason. An item that nothing reads has the reason only (F391).
 */
export function ReadNowButton({
  entity,
  loading,
  onRead,
  primary = false,
}: {
  readonly entity: SourceEntityStatus;
  readonly loading: boolean;
  readonly onRead: (id: number) => void;
  /** On the page of the item it is the main button. */
  readonly primary?: boolean;
}): JSX.Element {
  const session = useSession();
  const reader = readerOf(entity);
  if (reader === null) {
    return (
      <span className="ecr-src-muted ecr-src-wrap" data-entity-reads-nothing={entity.code}>
        {t('sources.readNow.nothing')}
      </span>
    );
  }

  // The right the server asks for the synchronisation of a stream, besides the one of this page.
  const forbidden = reader.kind === 'Calculation' && (reader.id === null || !can(session.data, 'Calculation.ManageSourceBinding'));
  const disabled = !entity.isActive || forbidden;
  const own = {
    loading,
    disabled,
    onClick: () => onRead(entity.id),
    'data-entity-collect': entity.code,
    children: t('sources.entityPage.readNow'),
  };

  return (
    <Hint
      label={entity.isActive ? t('sources.readNow.calculationRight') : t('sources.entityActive.collectDisabled')}
      disabled={!disabled}
      focusable={disabled}
    >
      <span>
        {primary ? <Button variant="filled" {...own} /> : <Button size="xs" variant="default" {...own} />}
      </span>
    </Hint>
  );
}
