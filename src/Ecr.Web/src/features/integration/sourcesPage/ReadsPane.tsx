import { Suspense, useMemo, useState, type JSX } from 'react';
import { Anchor, Button, Loader, Select, TextInput, VisuallyHidden } from '@mantine/core';
import { Link } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { formatLocale, formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { FilterInline, FilterRow } from '@/shared/ui/FilterBar';
import { useFieldDraft } from '@/shared/ui/useFieldDraft';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import type { DataSource } from '../dataSourceApi';
import { SourceEntitiesTab } from '../lazyDataSourceForm';
import { sourceEntityLabel } from '../sourceEntityKind';
import {
  connectionNameOf,
  filterReads,
  inState,
  isDraft,
  problemsFirst,
  ReadStates,
  readStateOf,
  scheduleText,
  writesTo,
  type ReadListContext,
  type ReadState,
} from './model';
import { Tag } from './parts';
import { itemHref } from './place';
import { GapText, kindText, LastReadText, ReadNowButton, WritesToText } from './ReadCells';

/** Rows shown at once; the rest by "Show more". */
const PageSize = 50;

export interface ReadsPaneProps {
  /** Items of the chosen connection, or of all. */
  readonly rows: readonly SourceEntityStatus[];
  /** The connection; `null` - all of them: the row names its connection and there is no setup. */
  readonly source: DataSource | null;
  readonly context: ReadListContext;
  /** Without the right to schedules there is no such column. */
  readonly canSchedule: boolean;
  /** May the person see the setup; `null` - there is none here. */
  readonly setup: 'edit' | 'view' | null;
  readonly mayCollect: boolean;
  readonly collectingId: number | null;
  readonly onCollect: (id: number) => void;
}

/** "What is read": counters that filter, filters, and one table - by state or by setup. */
export function ReadsPane({
  rows,
  source,
  context,
  canSchedule,
  setup,
  mayCollect,
  collectingId,
  onCollect,
}: ReadsPaneProps): JSX.Element {
  const [show, setShow] = useUrlState('show');
  const [search, setSearch] = useUrlState('q');
  const [writes, setWrites] = useUrlState('writes');
  const [schedule, setSchedule] = useUrlState('schedule');
  const [columns, setColumns] = useUrlState('columns');
  const setParams = useUrlParamsSetter();
  const field = useFieldDraft(search ?? '');

  const state = readStateOf(show);
  const all = source === null;
  const shown = useMemo(
    () => problemsFirst(filterReads(rows, { search: search ?? '', state, writes, schedule: canSchedule ? schedule : null }, context)),
    [rows, search, state, writes, schedule, canSchedule, context],
  );
  const schedules = useMemo(
    () => [...new Set(rows.map((row) => scheduleText(context.schedules.get(row.id))))].sort(),
    [rows, context],
  );
  const filtered = state !== null || (search ?? '') !== '' || writes !== null || schedule !== null;
  const clear = (): void => {
    field.setValue('');
    setParams({ show: null, q: null, writes: null, schedule: null });
  };
  const showSetup = setup !== null && columns === 'setup';

  // `null` - the order of the page: problems first. A chosen order stays while the person types in the search.
  const [sort, setSort] = useState<Sort | null>(null);
  // Another set of rows starts from its beginning, in both sets of columns.
  const rowSet = `${show ?? ''}|${search ?? ''}|${writes ?? ''}|${schedule ?? ''}`;
  const [opened, setOpened] = useState({ rowSet, limit: PageSize });
  const limit = opened.rowSet === rowSet ? opened.limit : PageSize;
  const ordered = useMemo(() => (showSetup ? shown : sortReads(shown, sort, context)), [showSetup, shown, sort, context]);
  const page = ordered.slice(0, limit);

  return (
    <div data-reads-pane="" data-table-state={shown.length > 0 ? 'data' : 'filtered'}>
      <div className="ecr-src-stats" role="group" aria-label={t('sources.page.statesLabel')}>
        {ReadStates.map((value) => {
          const count = rows.filter((row) => inState(row, value)).length;

          return (
            <button
              key={value}
              type="button"
              aria-pressed={state === value}
              data-tone={count === 0 || value === 'inactive' ? undefined : value === 'failed' ? 'danger' : 'warning'}
              onClick={() => setShow(state === value ? null : value)}
              data-read-state={value}
            >
              <b>{formatNumber(count)}</b>
              {stateText(value)}
            </button>
          );
        })}
      </div>

      <FilterRow mb="xs">
        <TextInput
          size="xs"
          miw={240}
          aria-label={all ? t('sources.page.searchAll') : t('sources.page.searchOne')}
          placeholder={all ? t('sources.page.searchAll') : t('sources.page.searchOne')}
          value={field.value}
          onFocus={field.onFocus}
          onBlur={field.onBlur}
          onChange={(event) => {
            field.setValue(event.currentTarget.value);
            setSearch(event.currentTarget.value);
          }}
          data-reads-search=""
        />
        <Select
          size="xs"
          miw={190}
          aria-label={t('sources.cards.colWritesTo')}
          placeholder={t('sources.page.anyDestination')}
          data={[
            { value: 'Calculation', label: t('sources.cards.writesCalc') },
            { value: 'Registry', label: t('sources.cards.writesRegistry') },
            { value: 'None', label: t('sources.cards.writesNothing') },
          ]}
          value={writes}
          onChange={setWrites}
          clearable
          clearButtonProps={{ 'aria-label': t('filters.clear') }}
        />
        {canSchedule && (
          <Select
            size="xs"
            miw={190}
            aria-label={t('sources.cards.colSchedule')}
            placeholder={t('sources.page.anySchedule')}
            data={schedules}
            value={schedule}
            onChange={setSchedule}
            clearable
            clearButtonProps={{ 'aria-label': t('filters.clear') }}
          />
        )}
        {filtered && (
          <FilterInline>
            <Button size="xs" variant="default" onClick={clear} data-clear-filters="">
              {t('sources.page.clearFilters')}
            </Button>
          </FilterInline>
        )}
        {setup !== null && (
          <FilterInline ml="auto">
            <div className="ecr-src-seg" role="group" aria-label={t('sources.page.columnsLabel')}>
              <button type="button" aria-pressed={!showSetup} onClick={() => setColumns(null)} data-columns="state">
                {t('sources.page.columnsState')}
              </button>
              <button type="button" aria-pressed={showSetup} onClick={() => setColumns('setup')} data-columns="setup">
                {t('sources.page.columnsSetup')}
              </button>
            </div>
          </FilterInline>
        )}
      </FilterRow>

      {shown.length === 0 ? (
        <div className="ecr-src-empty" role="status" data-reads-nothing="">
          <h3>{t('sources.page.nothingMatches')}</h3>
          <p>{t('sources.page.nothingMatchesHint')}</p>
        </div>
      ) : showSetup && source !== null ? (
        <Suspense fallback={<Loader size="sm" />}>
          <SourceEntitiesTab source={source} rows={page} readOnly={setup === 'view'} />
        </Suspense>
      ) : (
        <ReadsTable
          rows={page}
          sort={sort}
          onSort={setSort}
          all={all}
          context={context}
          canSchedule={canSchedule}
          mayCollect={mayCollect}
          collectingId={collectingId}
          onCollect={onCollect}
        />
      )}
      {ordered.length > page.length && (
        <div className="ecr-src-more" data-reads-more="">
          <span role="status">{t('sources.page.shownOf', { shown: formatNumber(page.length), total: formatNumber(ordered.length) })}</span>
          <Button size="xs" variant="default" onClick={() => setOpened({ rowSet, limit: limit + PageSize })}>
            {t('list.showMore')}
          </Button>
        </div>
      )}
    </div>
  );
}

function stateText(state: ReadState): string {
  switch (state) {
    case 'failed':
      return t('sources.page.stateFailed');
    case 'gap':
      return t('sources.page.stateGap');
    case 'never':
      return t('sources.page.stateNever');
    case 'inactive':
      return t('sources.page.inactive');
  }
}

type SortKey = 'name' | 'writes' | 'schedule' | 'last' | 'gap';
interface Sort {
  readonly key: SortKey;
  readonly descending: boolean;
}

function sortValue(entity: SourceEntityStatus, key: SortKey, context: ReadListContext): string {
  switch (key) {
    case 'name':
      return sourceEntityLabel(entity);
    case 'writes':
      return writesTo(entity).label ?? '';
    case 'schedule':
      return scheduleText(context.schedules.get(entity.id));
    case 'last':
      return (entity.lastRun === null ? entity.readElsewhereAt : entity.lastRun.finishedAt) ?? '';
    case 'gap':
      return entity.isActive ? (entity.oldestGap ?? '') : '';
  }
}

function sortReads(rows: readonly SourceEntityStatus[], sort: Sort | null, context: ReadListContext): readonly SourceEntityStatus[] {
  if (sort === null) return rows;
  const collator = new Intl.Collator(formatLocale(), { numeric: true });
  const sign = sort.descending ? -1 : 1;

  return [...rows].sort((left, right) => {
    const a = sortValue(left, sort.key, context);
    const b = sortValue(right, sort.key, context);
    // An empty value is last in both directions.
    if (a === '' || b === '') return a === b ? 0 : a === '' ? 1 : -1;

    return sign * collator.compare(a, b);
  });
}

function ReadsTable({
  rows,
  sort,
  onSort,
  all,
  context,
  canSchedule,
  mayCollect,
  collectingId,
  onCollect,
}: Pick<ReadsPaneProps, 'rows' | 'context' | 'canSchedule' | 'mayCollect' | 'collectingId' | 'onCollect'> & {
  readonly all: boolean;
  readonly sort: Sort | null;
  readonly onSort: (sort: Sort | null) => void;
}): JSX.Element {
  const head = (key: SortKey, label: string): JSX.Element => (
    <th scope="col" aria-sort={sort?.key !== key ? 'none' : sort.descending ? 'descending' : 'ascending'}>
      <button
        type="button"
        onClick={() => onSort(sort?.key !== key ? { key, descending: false } : sort.descending ? null : { key, descending: true })}
        data-sort-key={key}
      >
        {label}
        {sort?.key === key && <span aria-hidden="true">{sort.descending ? ' ▼' : ' ▲'}</span>}
      </button>
    </th>
  );

  return (
    <table className="ecr-src-table" data-reads="" data-actions={mayCollect ? '' : undefined}>
      <caption><VisuallyHidden>{t('sources.page.whatIsRead')}</VisuallyHidden></caption>
      <thead>
        <tr>
          {head('name', t('sources.page.whatIsRead'))}
          {head('writes', t('sources.cards.colWritesTo'))}
          {canSchedule && head('schedule', t('sources.cards.colSchedule'))}
          {head('last', t('sources.cards.colLastRead'))}
          {head('gap', t('sources.page.colGap'))}
          {mayCollect && (
            <th scope="col">
              <VisuallyHidden>{t('sources.page.colActions')}</VisuallyHidden>
            </th>
          )}
        </tr>
      </thead>
      <tbody>
        {rows.map((entity) => {
          const schedule = context.schedules.get(entity.id);
          const label = sourceEntityLabel(entity);
          const kind = kindText(entity);
          const connection = all ? connectionNameOf(entity, context.connectionNames) : '';

          return (
            <tr
              key={entity.id}
              data-connection-entity={entity.code}
              data-inactive={entity.isActive ? undefined : ''}
              // A screen reader does not see grey as "switched off": the name of the row says it.
              aria-label={entity.isActive ? undefined : `${label} — ${t('sources.inactive')}`}
            >
              <td>
                <Anchor
                  component={Link}
                  to={itemHref(entity.id)}
                  size="sm"
                  className="ecr-src-wrap"
                  title={entity.entityPath ?? entity.code}
                  data-entity-open={entity.code}
                >
                  {label}
                </Anchor>
                {entity.isActive && isDraft(entity, schedule) && (
                  <>
                    {' '}
                    <span data-entity-draft={entity.code}>
                      <Tag tone="warning">{t('sources.page.draft')}</Tag>
                    </span>
                  </>
                )}
                {!entity.isActive && (
                  <>
                    {' '}
                    <span data-entity-inactive={entity.code}>
                      <Tag tone="muted">{t('sources.inactive')}</Tag>
                    </span>
                  </>
                )}
                <span className="ecr-src-two">{[kind, connection].filter((text) => text.length > 0).join(' · ')}</span>
              </td>
              <td data-writes-to={writesTo(entity).kind}>
                <WritesToText entity={entity} />
              </td>
              {canSchedule && (
                <td className="ecr-src-schedule">
                  {schedule !== undefined && !schedule.isEnabled ? (
                    <Tag tone="muted">{scheduleText(schedule)}</Tag>
                  ) : (
                    scheduleText(schedule)
                  )}
                </td>
              )}
              <td>
                <LastReadText entity={entity} />
              </td>
              <td>
                <GapText entity={entity} />
              </td>
              {mayCollect && (
                <td>
                  <ReadNowButton entity={entity} loading={collectingId === entity.id} onRead={onCollect} />
                </td>
              )}
            </tr>
          );
        })}
      </tbody>
    </table>
  );
}
