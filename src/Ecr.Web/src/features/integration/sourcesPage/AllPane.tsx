import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { dataSourceName } from '../dataSourceName';
import type { DataSource } from '../dataSourceApi';
import { NotAppliedPane, RunsPane } from './lazyPanes';
import type { ReadListContext } from './model';
import { Notice, PaneHeading } from './parts';
import { PaneTabs } from './PaneTabs';
import { connectionHref } from './place';
import { ReadsPane } from './ReadsPane';
import { ReadsState, type ReadsQuery } from './ReadsState';
import { Everything } from './scope';

/** "All connections": the page as it opens. */
export function AllPane({
  reads,
  connections,
  context,
  simulated,
  canSchedule,
  mayCollect,
  collectingId,
  onCollect,
}: {
  readonly reads: ReadsQuery;
  readonly connections: readonly DataSource[];
  readonly context: ReadListContext;
  /** The rights are there, but the server refuses every change. */
  readonly simulated: boolean;
  readonly canSchedule: boolean;
  readonly mayCollect: boolean;
  readonly collectingId: number | null;
  readonly onCollect: (id: number) => void;
}): JSX.Element {
  const rows = reads.data ?? [];
  const refused = connections.filter((source) => source.credentialsState === 'Rejected' || source.credentialsState === 'Unreadable');

  return (
    <section data-all-connections="">
      <PaneHeading>{t('sources.page.all')}</PaneHeading>
      <span className="ecr-src-muted">{t('sources.page.allHint')}</span>
      {simulated && <Notice data-sources-simulation-read-only="">{t('deny.SimulationReadOnly')}</Notice>}
      <PaneTabs
        label={t('sources.page.all')}
        tabs={[
          {
            value: 'read',
            label: t('sources.page.whatIsRead'),
            count: reads.data === undefined ? null : rows.length,
            render: () => (
              <div data-source-entities="">
                {refused.map((source) => (
                  <Notice
                    key={source.code}
                    tone="danger"
                    data-refused-connection={source.code}
                    action={
                      <Button
                        component={Link}
                        to={connectionHref(source.code)}
                        size="xs"
                        variant="default"
                        aria-label={`${t('sources.page.openConnection')}: ${dataSourceName(source)}`}
                      >
                        {t('sources.page.openConnection')}
                      </Button>
                    }
                  >
                    <strong>{`${dataSourceName(source)}: `}</strong>
                    {t(source.credentialsState === 'Rejected' ? 'sources.credentialsRejected' : 'sources.credentialsUnreadable')}
                  </Notice>
                ))}
                <ReadsState
                  query={reads}
                  empty={rows.length === 0}
                  emptyTitle={t('sources.page.allEmpty')}
                  emptyHint={t('sources.page.allEmptyHint')}
                >
                  <ReadsPane
                    rows={rows}
                    source={null}
                    context={context}
                    canSchedule={canSchedule}
                    setup={null}
                    mayCollect={mayCollect}
                    collectingId={collectingId}
                    onCollect={onCollect}
                  />
                </ReadsState>
              </div>
            ),
          },
          { value: 'runs', label: t('sources.page.history'), render: () => <RunsPane scope={Everything} /> },
          { value: 'notApplied', label: t('sources.page.notApplied'), render: () => <NotAppliedPane scope={Everything} /> },
        ]}
      />
    </section>
  );
}

/** Items of a connection that is not in the list (deleted, or no right to it): what was read stays visible, there is nothing to change. */
export function OrphanPane({
  name,
  id,
  reads,
  context,
  canSchedule,
}: {
  readonly name: string;
  readonly id: number;
  readonly reads: ReadsQuery;
  readonly context: ReadListContext;
  readonly canSchedule: boolean;
}): JSX.Element {
  const rows = (reads.data ?? []).filter((entity) => entity.dataSourceId === id);
  const scope = { connection: { id, code: name }, entityId: null };

  return (
    <section data-orphan-connection={name}>
      <PaneHeading>{name}</PaneHeading>
      <span className="ecr-src-muted">{t('sources.page.notInList')}</span>
      <PaneTabs
        label={name}
        tabs={[
          {
            value: 'entities',
            label: t('sources.page.whatIsRead'),
            count: rows.length,
            render: () => (
              <ReadsPane
                rows={rows}
                source={null}
                context={context}
                canSchedule={canSchedule}
                setup={null}
                mayCollect={false}
                collectingId={null}
                onCollect={() => undefined}
              />
            ),
          },
          { value: 'runs', label: t('sources.page.history'), render: () => <RunsPane scope={scope} /> },
          { value: 'notApplied', label: t('sources.page.notApplied'), render: () => <NotAppliedPane scope={scope} /> },
        ]}
      />
    </section>
  );
}
