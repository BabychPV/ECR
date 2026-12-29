import { Suspense, useState, type JSX } from 'react';
import { Badge, Box, Button, Group, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { isHumanOrigin } from '@/features/audit/api';
import { collectionRunErrorText } from '@/features/integration/collectionRunMessage';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { formatMonthYear } from '@/shared/format/period';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import type { ListPart } from '@/shared/ui/listPart';
import { fetchCellSource, type CellFoldView, type CellRef, type CellSourceItem, type CellSourceView } from './api';
import { formatProjectTime, formatUtcMoment, piValueText, type CellEventSourceItem } from './eventsApi';
import { ComparisonCell } from './PiEventAttributes';
import { lastCollectionItems } from './lastCollectionItems';
import { exactDecimal } from './RawPointsTable';
import { CellBindingBlock } from './CellBindingBlock';

/** Window with the chart and points — a separate lazy chunk: it is opened rarely, while the section is seen in every cell. */
const CellSourceModal = lazyPart(async () => ({ default: (await import('./CellSourceModal')).CellSourceModal }), DialogNotLoaded);

/**
 * «Where this value comes from» (`D-463`) — a section of the document inspector's Info tab for a cell fed by a PI mapping.
 *
 * ⛔ Access is exactly access to the cell: the server answers with the same 404 as the slice for anything the person does not see,
 * and only points of the cell's PERIOD window. The client decides nothing itself: a cell without a mapping gives an empty
 * list — and there is simply no section.
 *
 * ⚠ The request is made only when the Info tab is open and a cell is selected (the component is mounted there), with a per-cell cache:
 * moving the cursor back and forth does not repeat requests.
 */
export function CellSourceSection({ cell }: { readonly cell: CellRef }): JSX.Element | null {
  const query = useQuery({
    queryKey: ['cellSource', cell.documentId, cell.tableInstanceId, cell.rowKey, cell.columnDefId],
    queryFn: () => fetchCellSource(cell),
    staleTime: 60_000,
    retry: false,
  });

  // ⚠ Error and loading are silent: the section is auxiliary, and an access refusal here means «do not show».
  if (query.data === undefined) return null;

  // D-465: a PI event row (`EF-…`) — the event and attribute of this column; collection mapping — tag and aggregation.
  return (
    <>
      {query.data.sources.length > 0 && <Sources cell={cell} view={query.data} />}
      {query.data.emptyWindow != null && (
        <Box mt="md" data-cell-source="">
          <Title order={3} size="h5" mb="xs">
            {t('cellSource.title')}
          </Title>
          <EmptyCellNote wait={query.data.emptyWindow === 'ComesBack' ? 'comesBack' : 'stillAsked'} />
        </Box>
      )}
      {query.data.eventSources.length > 0 && <EventSources items={query.data.eventSources} part={query.data.eventSourcesPart} />}
    </>
  );
}

/**
 * «Where this value comes from» for a cell of a PI event row (`D-465`): the event (ID, name, time in the project zone with UTC), template,
 * attribute, what was last read from PI, what the sync would write, what is in the cell, comparison with the reason, link state and
 * last sync. Access is exactly access to the cell (server).
 */
function EventSources({
  items,
  part,
}: {
  readonly items: readonly CellEventSourceItem[];
  readonly part: ListPart | null | undefined;
}): JSX.Element {
  return (
    <Box mt="md" data-cell-event-source="">
      <Title order={3} size="h5" mb="xs">
        {t('cellSource.title')}
      </Title>
      <Text size="xs" c="dimmed" mb="xs">
        {t('cellSource.eventHint')}
      </Text>
      <Stack gap="md">
        {items.map((item) => (
          <KeyValue key={`${String(item.mapId)}:${String(item.event.linkId)}`} items={eventItems(item)} />
        ))}
      </Stack>
      <ListPartNote part={part} />
    </Box>
  );
}

function eventItems(item: CellEventSourceItem): KeyValueItem[] {
  const { event, attribute } = item;

  return [
    {
      label: t('cellSource.event'),
      value: (
        <Stack gap="xs">
          <Text size="sm">{event.eventName ?? event.eventId}</Text>
          <Text size="xs" c="dimmed" ff="monospace" data-cell-event-id="">
            {event.eventId}
          </Text>
        </Stack>
      ),
    },
    {
      label: t('cellSource.template'),
      value: (
        <Group gap="xs" wrap="nowrap">
          <Text size="sm">{item.sourceEntityName ?? item.sourceEntityCode}</Text>
          {!item.mapIsActive && (
            <Badge size="xs" color="statusWarning" variant="light">
              {t('cellSource.paused')}
            </Badge>
          )}
        </Group>
      ),
    },
    {
      label: t('cellSource.eventTime'),
      value: (
        <Stack gap="xs">
          <Text size="sm" title={formatUtcMoment(event.startUtc)}>
            {formatProjectTime(event.startUtc, event.timeZoneId, event.startLocal)}
            {event.endUtc === null
              ? ` · ${t('piEvents.stillOpen')}`
              : ` → ${formatProjectTime(event.endUtc, event.timeZoneId, event.endLocal)}`}
          </Text>
          <Text size="xs" c="dimmed">
            {formatUtcMoment(event.startUtc)}
          </Text>
        </Stack>
      ),
    },
    { label: t('cellSource.element'), value: event.primaryElement, mono: true },
    { label: t('cellSource.attribute'), value: attribute.attribute, mono: true },
    {
      label: t('piEvents.piValue'),
      value: `${piValueText(attribute)}${attribute.piUnit === null ? '' : ` ${attribute.piUnit}`}`,
      mono: true,
    },
    { label: t('piEvents.expected'), value: attribute.expectedValue ?? '—', mono: true },
    { label: t('cellSource.storedValue'), value: attribute.cellValue ?? '—', mono: true },
    { label: t('piEvents.comparison'), value: <ComparisonCell attribute={attribute} /> },
    { label: t('cellSource.linkStatus'), value: event.status, mono: true },
    { label: t('piEvents.modified'), value: <Timestamp value={event.sourceModifiedUtc} /> },
    { label: t('piEvents.lastSync'), value: <Timestamp value={event.lastSyncAt} /> },
  ];
}

function Sources({ cell, view }: { readonly cell: CellRef; readonly view: CellSourceView }): JSX.Element {
  const [opened, setOpened] = useState<CellSourceItem | null>(null);

  return (
    <Box mt="md" data-cell-source="">
      <Title order={3} size="h5" mb="xs">
        {t('cellSource.title')}
      </Title>
      <Text size="xs" c="dimmed" mb="xs">
        {t('cellSource.hint')}
      </Text>
      <EmptyCellNote wait={emptyCellWait(view)} />
      {/* ✎ D-603: a bound cell — the window span, the PI value against the cell, the manual value. */}
      {view.binding != null && (
        <Box mb="md">
          <CellBindingBlock binding={view.binding} unit={view.sources[view.sources.length - 1]?.targetUnitCode} />
        </Box>
      )}
      <Stack gap="md">
        {view.sources.map((source) => (
          <Stack key={source.mapId} gap="xs">
            <KeyValue items={items(view, source)} />
            {source.events.length > 0 && (
              <Stack gap="xs" data-cell-source-events="">
                <Text size="xs" fw={500}>
                  {t('cellSource.events')}
                </Text>
                {source.events.map((event) => (
                  <Group key={event.id} gap="xs" wrap="nowrap" align="flex-start">
                    <StatusBadge kind="coverage" state={event.status} />
                    <Text size="xs" style={{ whiteSpace: 'pre-wrap' }}>
                      {event.details == null ? '—' : collectionRunErrorText(event.details)}
                    </Text>
                  </Group>
                ))}
                <ListPartNote part={source.eventsPart} />
              </Stack>
            )}
            <Group>
              <Button size="xs" variant="light" onClick={() => setOpened(source)} data-cell-source-open="">
                {t('cellSource.showPoints', { count: source.pointCount })}
              </Button>
            </Group>
          </Stack>
        ))}
      </Stack>
      <ListPartNote part={view.sourcesPart} />
      {opened !== null && (
        <Suspense fallback={null}>
          <CellSourceModal cell={cell} view={view} source={opened} onClose={() => setOpened(null)} />
        </Suspense>
      )}
    </Box>
  );
}

/** F145: what becomes of an empty cell of a source: the next load writes its number, the source has not given one yet, or nobody asks it. */
type EmptyCellWait = 'comesBack' | 'stillAsked' | 'sourceOff';

function emptyCellText(wait: EmptyCellWait): string {
  switch (wait) {
    case 'comesBack':
      return t('cellSource.emptyComesBack');
    case 'stillAsked':
      return t('cellSource.emptyStillAsked');
    case 'sourceOff':
      return t('cellSource.emptySourceOff');
  }
}

function EmptyCellNote({ wait }: { readonly wait: EmptyCellWait | null }): JSX.Element | null {
  if (wait === null) return null;

  return (
    <Text size="sm" mb="xs" data-cell-source-waits={wait}>
      {emptyCellText(wait)}
    </Text>
  );
}

/** A bound cell says it by its values, a mapped one by its journal: the newest entry is of a person and empty. */
function emptyCellWait(view: CellSourceView): EmptyCellWait | null {
  if (view.binding != null) {
    const { binding } = view;
    if (binding.cellValue !== null || binding.override !== null || binding.closedMonth != null) return null;
    // The mapping the binding stands on is the last of the list.
    if (view.sources[view.sources.length - 1]?.sourceIsActive === false) return 'sourceOff';
    return binding.piValue === null ? 'stillAsked' : 'comesBack';
  }

  const emptied = view.sources.filter(
    ({ isActive, fold }) =>
      isActive &&
      fold != null &&
      isHumanOrigin(fold.storedOrigin) &&
      (fold.storedValue == null || fold.storedValue === ''),
  );
  const asked = emptied.filter(({ sourceIsActive }) => sourceIsActive !== false);
  if (asked.some(({ fold }) => fold?.state === 'Value')) return 'comesBack';
  if (asked.some(({ fold }) => fold?.state === 'NoData')) return 'stillAsked';
  return emptied.length > asked.length ? 'sourceOff' : null;
}

function items(view: CellSourceView, source: CellSourceItem): KeyValueItem[] {
  return [
    { label: t('cellSource.tag'), value: source.sourcePath, mono: true },
    { label: t('cellSource.entity'), value: source.sourceEntityName ?? source.sourceEntityCode },
    {
      label: t('cellSource.aggregation'),
      value: (
        <Group gap="xs" wrap="nowrap">
          <Text size="sm">{source.aggregation ?? '—'}</Text>
          {!source.isActive && (
            <Badge size="xs" color="statusWarning" variant="light">
              {t('cellSource.paused')}
            </Badge>
          )}
        </Group>
      ),
    },
    {
      label: t('cellSource.units'),
      value:
        source.sourceUnitCode == null && source.targetUnitCode == null
          ? null
          : `${source.sourceUnitCode ?? '—'} → ${source.targetUnitCode ?? '—'}`,
      mono: true,
    },
    { label: t('cellSource.window'), value: <WindowLabel view={view} /> },
    { label: t('cellSource.points'), value: String(source.pointCount), mono: true },
    ...foldItems(source),
    ...lastCollectionItems(source.lastCollection),
  ];
}

/**
 * Aggregation window: for a month column — the month name (D-462: column M3 of an annual period aggregates only March), then
 * exact bounds in UTC instants; without a window — «not a cell of this period».
 */
function WindowLabel({ view }: { readonly view: CellSourceView }): JSX.Element {
  if (view.periodFromUtc == null || view.periodToUtc == null) {
    return <Text size="sm">{t('cellSource.noWindow')}</Text>;
  }

  return (
    <Stack gap="xs" data-cell-source-window={view.windowMonth ?? 'period'}>
      {view.windowMonth != null && (
        <Text size="sm" fw={500}>
          {t('cellSource.windowMonth', {
            month: formatMonthYear(Math.floor(view.windowPeriodKey / 100), view.windowMonth),
          })}
        </Text>
      )}
      <Text size="sm">
        <Timestamp value={view.periodFromUtc} /> — <Timestamp value={view.periodToUtc} />
      </Text>
    </Stack>
  );
}

/** «Value by the aggregation rule» and what is in the cell — only what is known from the cell's own change log. */
function foldItems(source: CellSourceItem): KeyValueItem[] {
  const fold = source.fold;
  if (fold == null) return [];

  const unit = source.targetUnitCode == null ? '' : ` ${source.targetUnitCode}`;

  return [
    {
      label: t('cellSource.foldValue'),
      value:
        fold.state === 'Value' && fold.value != null ? (
          <Text size="sm" ff="monospace" data-cell-source-fold="">
            {`${exactDecimal(fold.value)}${unit}`}
          </Text>
        ) : (
          <Text size="sm" c="dimmed" data-cell-source-fold={fold.state}>
            {foldStateText(fold.state)}
          </Text>
        ),
    },
    {
      label: t('cellSource.storedValue'),
      value: (
        <Group gap="xs" wrap="nowrap">
          <Text size="sm" ff="monospace">
            {fold.storedValue == null ? '—' : exactDecimal(fold.storedValue)}
          </Text>
          <ComparisonBadge fold={fold} />
        </Group>
      ),
    },
  ];
}

function ComparisonBadge({ fold }: { readonly fold: CellFoldView }): JSX.Element | null {
  const text = comparisonText(fold.comparison);
  if (text === null) return null;

  return (
    <Badge
      size="xs"
      miw="max-content"
      variant="light"
      color={fold.comparison === 'Match' ? 'statusSuccess' : 'statusWarning'}
      data-cell-source-comparison={fold.comparison}
    >
      {text}
    </Badge>
  );
}

/** Literal `t(...)`: a key from a variable would require an entry in `EndpointCoverageTests.DynamicKeySites`. */
function comparisonText(comparison: string): string | null {
  switch (comparison) {
    case 'Match':
      return t('cellSource.compareMatch');
    case 'ManualEdit':
      return t('cellSource.compareManualEdit');
    case 'NotUpdated':
      return t('cellSource.compareNotUpdated');
    case 'NotWritten':
      return t('cellSource.compareNotWritten');
    default:
      return null;
  }
}

function foldStateText(state: string): string {
  switch (state) {
    case 'NoData':
      return t('cellSource.foldNoData');
    case 'Cleared':
      return t('cellSource.foldCleared');
    case 'MixedUnits':
      return t('cellSource.foldMixedUnits');
    case 'UnitFailure':
      return t('cellSource.foldUnitFailure');
    case 'TooManyPoints':
      return t('cellSource.foldTooManyPoints');
    case 'NoAggregation':
      return t('cellSource.foldNoAggregation');
    default:
      return state;
  }
}
