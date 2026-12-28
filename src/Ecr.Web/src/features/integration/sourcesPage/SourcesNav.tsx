import { useState, type JSX } from 'react';
import { Button, TextInput } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatCount, formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { PageHeader } from '@/shared/ui/PageHeader';
import { transportLabel, type NavConnection } from './model';
import { AllHref, connectionHref, TrashHref } from './place';

/** With more connections than this the list gets a search field. */
const SearchFrom = 8;

/** The left side of the Sources page: the connections, "All connections" above them and the trash at the bottom. */
export function SourcesNav({
  connections,
  current,
  attention,
  itemsKnown,
  showTrash,
  onNew,
}: {
  readonly connections: readonly NavConnection[];
  /** Code of the chosen connection, `all` or `trash`. */
  readonly current: { readonly kind: 'all' | 'trash' } | { readonly kind: 'connection'; readonly code: string };
  /** How many items need attention, over all connections. */
  readonly attention: number;
  /** `false` - what is read is not known (not loaded, refused): the numbers are not shown, and not as zero. */
  readonly itemsKnown: boolean;
  readonly showTrash: boolean;
  /** `null` - no right to create, or there is nothing yet and the button stands in the middle of the page. */
  readonly onNew: (() => void) | null;
}): JSX.Element {
  const [find, setFind] = useState('');
  const needle = find.trim().toLocaleLowerCase();
  const shown =
    needle.length === 0
      ? connections
      : connections.filter((entry) => `${entry.name} ${entry.code}`.toLocaleLowerCase().includes(needle));

  return (
    <nav className="ecr-src-side" aria-label={t('sources.connections')} data-sources-nav="">
      <div className="ecr-src-side-head">
        <PageHeader
          title={t('sources.title')}
          description={null}
          actions={
            onNew === null ? undefined : (
              <Button size="xs" variant="default" onClick={onNew} data-new-connection="">
                {t('sources.newConnection')}
              </Button>
            )
          }
        />
      </div>
      {connections.length > SearchFrom && (
        <div className="ecr-src-find">
          <TextInput
            size="xs"
            aria-label={t('sources.page.findConnection')}
            placeholder={t('sources.page.findConnection')}
            value={find}
            onChange={(event) => setFind(event.currentTarget.value)}
            data-find-connection=""
          />
        </div>
      )}
      {connections.length > 0 && (
        <>
          <ul data-fixed="">
            <li>
              <Link className="ecr-src-conn" to={AllHref} data-single="" aria-current={current.kind === 'all' ? 'page' : undefined} data-nav-all="">
                <span className="ecr-src-conn-name">{t('sources.page.all')}</span>
                {itemsKnown && attention > 0 && <Attention count={attention} />}
              </Link>
            </li>
          </ul>
          <div className="ecr-src-sep" />
          <ul data-nav-connections="">
            {shown.map((entry) => (
              <li key={entry.code}>
                <Link
                  className="ecr-src-conn"
                  to={connectionHref(entry.code)}
                  aria-current={current.kind === 'connection' && current.code === entry.code ? 'page' : undefined}
                  data-inactive={entry.isActive ? undefined : ''}
                  data-nav-connection={entry.code}
                >
                  <span className="ecr-src-conn-name" title={entry.name}>
                    {entry.name}
                  </span>
                  <span className="ecr-src-conn-sub">{secondLine(entry, itemsKnown)}</span>
                  {itemsKnown && entry.attention > 0 && <Attention count={entry.attention} danger={entry.credentials !== null} />}
                </Link>
              </li>
            ))}
            {shown.length === 0 && (
              <li className="ecr-src-conn ecr-src-muted" role="status">
                {t('sources.page.noConnectionFound')}
              </li>
            )}
          </ul>
        </>
      )}
      {showTrash && (
        <>
          <div className="ecr-src-fill" />
          <div className="ecr-src-sep" />
          <ul data-fixed="">
            <li>
              <Link className="ecr-src-conn" to={TrashHref} data-single="" aria-current={current.kind === 'trash' ? 'page' : undefined} data-nav-trash="">
                <span className="ecr-src-conn-name">{t('sources.page.trash')}</span>
              </Link>
            </li>
          </ul>
        </>
      )}
    </nav>
  );
}

function secondLine(entry: NavConnection, itemsKnown: boolean): JSX.Element | string {
  if (entry.credentials !== null) {
    return (
      <span className="ecr-src-danger" data-nav-credentials={entry.credentials}>
        {t(entry.credentials === 'Rejected' ? 'sources.credentialsRejectedBadge' : 'sources.credentialsUnreadableBadge')}
      </span>
    );
  }
  const transport = transportLabel(entry.transport);
  if (!entry.isActive) return `${transport} · ${t('sources.page.inactive')}`;
  if (!itemsKnown) return transport;

  return `${transport} · ${entry.items === 0 ? t('sources.page.nothingRead') : formatCount(entry.items, 'sources.page.items')}`;
}

function Attention({ count, danger = false }: { readonly count: number; readonly danger?: boolean }): JSX.Element {
  const text = formatCount(count, 'sources.page.needAttention');

  return (
    <span className="ecr-src-count" data-tone={danger ? 'danger' : undefined} title={text}>
      <span aria-hidden="true">{formatNumber(count)}</span>
      <span className="mantine-visually-hidden">{text}</span>
    </span>
  );
}
