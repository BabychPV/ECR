import { routes } from '@/app/routes';
import { noSourcesYet, SourcesSetupLink } from '@/features/integration/SourcesSetupLink';
import { Suspense, useMemo, useState, type JSX } from 'react';
import { Anchor, Button, Card, Group, SegmentedControl, Select, Skeleton, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import {
  fetchRawCoverage,
  fetchRawExport,
  fetchRawPoints,
  fetchRawSeries,
  fetchRawTags,
  type RawCoverageView,
  type RawDataTagsView,
  type RawSeriesRef,
  type RawSeriesView,
} from '@/features/piData/api';
import { CoverageSummary } from '@/features/piData/CoverageSummary';
import { EntityCoverageEvents } from '@/features/piData/EntityCoverageEvents';
import {
  DefaultPreset,
  RangePresets,
  isRangePreset,
  presetWindow,
  type RangePreset,
} from '@/features/piData/rangePresets';
import { RawPointsTable } from '@/features/piData/RawPointsTable';
import { rangeOfUrl } from '@/features/piData/cellSourceRange';
import { saveBlob } from '@/shared/download/saveBlob';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { FilterRow } from '@/shared/ui/FilterBar';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useUrlNumber, useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';

/**
 * The chart is a separate lazy chunk (`D-132`): the table and coverage render immediately, the SVG chart follows.
 */
const SeriesChart = lazyPart(async () => ({ default: (await import('@/features/piData/SeriesChart')).SeriesChart }), PanelNotLoaded);

/** D-465: PI events (Event Frames) - their own lazy chunk: the time-series page does not load it. */
const PiEventsPanel = lazyPart(() => import('@/features/piData/PiEventsPanel'));

/** What the page shows: time series (`ext.RawDataPoint`) or PI events (`ext.SourceEventLink`). */
type PiDataView = 'series' | 'events';

/** Range selector value when the window is set by the URL `from`/`to`, not by a preset. */
const CustomRange = 'custom';

/**
 * "Data from PI" (`D-463`): what exactly collection brought from PI for an entity and tag - a chart for the window (up to a year), raw points
 * in pages, window coverage by collection and the events "why it did not land in documents", CSV.
 *
 * ⚠ Only what is already collected (`ext.RawDataPoint`): the screen does not go to PI live, so an unavailable source does not break the view.
 * ⚠ Entity, tag and window live in the URL (`FR-14.29`): the link can be shared with whoever is analysing the data.
 * ✎ D-603 (tail B): `from`/`to` (dates `yyyy-MM-dd`, `to` inclusive) - an arbitrary range with which the page is opened from
 * "Where does this value come from"; it overrides the preset until the person picks a preset (then `from`/`to` are removed).
 */
export function PiDataPage(): JSX.Element {
  const [entityId, setEntityId] = useUrlNumber('entity');
  const [tagParam, setTag] = useUrlState('tag');
  const [rangeParam] = useUrlState('range');
  const [viewParam, setView] = useUrlState('view');
  const [fromParam] = useUrlState('from');
  const [toParam] = useUrlState('to');
  const setParams = useUrlParamsSetter();
  const preset: RangePreset = isRangePreset(rangeParam) ? rangeParam : DefaultPreset;
  const custom = useMemo(() => rangeOfUrl(fromParam, toParam), [fromParam, toParam]);

  // ⚠ The window is computed once per preset (or URL range) change, not on every render: otherwise the query key would shift constantly.
  const window = useMemo(() => custom ?? presetWindow(preset, new Date()), [custom, preset]);

  const sources = useQuery({
    queryKey: ['sources'],
    queryFn: () => apiFetch<SourceEntityStatus[]>('/api/v1/sources'),
  });

  const tags = useQuery({
    queryKey: ['piData', 'tags', entityId],
    queryFn: () => fetchRawTags(entityId ?? 0),
    enabled: entityId !== null,
  });

  // The tag from the URL if it is among the entity's tags; otherwise the first one.
  const tag =
    tags.data?.tags.find((item) => item.sourcePath === tagParam)?.sourcePath ?? tags.data?.tags[0]?.sourcePath ?? null;
  const unit = tags.data?.tags.find((item) => item.sourcePath === tag)?.sourceUnitCode ?? null;
  const ref: RawSeriesRef | null = entityId === null || tag === null ? null : { entityId, path: tag, ...window };

  // D-465: an event-template entity (has event mappings) opens on "Events"; the switch is in the URL.
  const hasEvents = (tags.data?.eventMapCount ?? 0) > 0;
  const view: PiDataView = !hasEvents || viewParam === 'series' ? 'series' : 'events';

  return (
    <>
      <PageHeader
        title={t('piData.title')}
        // ✎ DOCUX (UI review 27.11): no sources - no entity, tag or range selection (the empty state leads to Sources).
        actions={
          noSourcesYet(sources.data) ? undefined : (
          <FilterRow>
            <Select
              size="xs"
              miw={240}
              label={t('piData.entity')}
              placeholder={t('piData.pickEntity')}
              searchable
              value={entityId === null ? null : String(entityId)}
              onChange={(value) => {
                setEntityId(value === null ? null : Number(value));
                setTag(null);
              }}
              data={(sources.data ?? []).map((source) => ({
                value: String(source.id),
                label: source.displayName ?? source.code,
              }))}
            />
            {hasEvents && (
              <SegmentedControl
                size="xs"
                aria-label={t('piData.viewLabel')}
                value={view}
                onChange={(value) => setView(value === 'series' ? 'series' : null)}
                data={[
                  { value: 'events', label: t('piData.viewEvents') },
                  { value: 'series', label: t('piData.viewSeries') },
                ]}
                data-pi-data-view=""
              />
            )}
            {view === 'series' && (
              <Select
                size="xs"
                miw={260}
                label={t('piData.tag')}
                searchable
                disabled={tags.data === undefined}
                value={tag}
                onChange={(value) => setTag(value)}
                data={(tags.data?.tags ?? []).map((item) => ({ value: item.sourcePath, label: item.sourcePath }))}
              />
            )}
            <Select
              size="xs"
              miw={180}
              label={t('piData.range')}
              allowDeselect={false}
              value={custom === null ? preset : CustomRange}
              onChange={(value) => {
                if (value === null || value === CustomRange) return;
                setParams({ range: value === DefaultPreset ? null : value, from: null, to: null });
              }}
              data={[
                ...(custom === null || fromParam === null || toParam === null
                  ? []
                  : [{ value: CustomRange, label: t('piData.rangeCustom', { from: fromParam, to: toParam }) }]),
                ...RangePresets.map((value) => ({ value, label: presetLabel(value) })),
              ]}
              data-pi-data-range=""
            />
            {view === 'series' && ref !== null && <ExportButton series={ref} />}
          </FilterRow>
          )
        }
      />

      <AsyncBoundary<SourceEntityStatus[]>
        isPending={sources.isPending}
        error={sources.error}
        data={sources.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('sources.empty')}
        emptyHint={t('sources.emptyHint')}
        emptyAction={<SourcesSetupLink href={routes.adminSources.path} />}
        onRetry={() => void sources.refetch()}
      >
        {() => null}
      </AsyncBoundary>

      {noSourcesYet(sources.data) ? null : entityId === null ? (
        <Text c="dimmed">{t('piData.pickHint')}</Text>
      ) : (
        <AsyncBoundary<RawDataTagsView>
          isPending={tags.isPending}
          error={tags.error}
          data={tags.data}
          skeleton="form"
          onRetry={() => void tags.refetch()}
        >
          {(loaded) =>
            view === 'events' ? (
              <Suspense fallback={<Skeleton height={320} />}>
                <PiEventsPanel entityId={loaded.sourceEntityId} window={window} />
              </Suspense>
            ) : (
              <Stack gap="lg">
                {ref !== null && <SeriesSection series={ref} unit={unit} />}
                <CoverageSection entityId={loaded.sourceEntityId} window={window} />
                {ref !== null && (
                  <Section title={t('piData.pointsTitle')}>
                    <RawPointsTable
                      queryKey={['piData', 'points', ref.entityId, ref.path, ref.fromUtc, ref.toUtc]}
                      load={(cursor) => fetchRawPoints(ref, cursor)}
                    />
                  </Section>
                )}
                <Section
                  title={t('piData.eventsTitle')}
                  hint={t('piData.eventsHint')}
                  extra={
                    <Anchor component={Link} to={`/admin/sources?entity=${String(loaded.sourceEntityId)}&tab=runs`} size="sm">
                      {t('piData.runsLink')}
                    </Anchor>
                  }
                >
                  <EntityCoverageEvents entityId={loaded.sourceEntityId} />
                </Section>
              </Stack>
            )
          }
        </AsyncBoundary>
      )}
    </>
  );
}

function SeriesSection({ series, unit }: { readonly series: RawSeriesRef; readonly unit: string | null }): JSX.Element {
  const query = useQuery({
    queryKey: ['piData', 'series', series.entityId, series.path, series.fromUtc, series.toUtc],
    queryFn: () => fetchRawSeries(series),
  });

  return (
    <Section title={t('piData.chartTitle')}>
      <AsyncBoundary<RawSeriesView>
        isPending={query.isPending}
        error={query.error}
        data={query.data}
        isEmpty={(data) => data.totalPoints === 0}
        emptyTitle={t('piData.pointsEmpty')}
        emptyHint={t('piData.pointsEmptyHint')}
        onRetry={() => void query.refetch()}
      >
        {(data) => (
          <Stack gap="xs">
            <Text size="xs" c="dimmed">
              {t('piData.chartMeta', {
                points: data.totalPoints,
                buckets: data.buckets.length,
                seconds: data.bucketSeconds,
              })}
            </Text>
            <Suspense fallback={<Skeleton height={220} />}>
              <SeriesChart series={data} unit={unit} />
            </Suspense>
          </Stack>
        )}
      </AsyncBoundary>
    </Section>
  );
}

function CoverageSection({
  entityId,
  window,
}: {
  readonly entityId: number;
  readonly window: { readonly fromUtc: string; readonly toUtc: string };
}): JSX.Element {
  const query = useQuery({
    queryKey: ['piData', 'coverage', entityId, window.fromUtc, window.toUtc],
    queryFn: () => fetchRawCoverage(entityId, window),
  });

  return (
    <Section title={t('piData.coverageTitle')} hint={t('piData.coverageHint')}>
      <AsyncBoundary<RawCoverageView>
        isPending={query.isPending}
        error={query.error}
        data={query.data}
        onRetry={() => void query.refetch()}
      >
        {(data) => <CoverageSummary coverage={data} />}
      </AsyncBoundary>
    </Section>
  );
}

function Section({
  title,
  hint,
  extra,
  children,
}: {
  readonly title: string;
  readonly hint?: string | undefined;
  readonly extra?: JSX.Element | undefined;
  readonly children: JSX.Element;
}): JSX.Element {
  return (
    <Card withBorder padding="md" component="section" aria-label={title}>
      <Group justify="space-between" align="baseline" mb="xs">
        <Title order={2} size="h4">
          {title}
        </Title>
        {extra}
      </Group>
      {hint !== undefined && (
        <Text size="sm" c="dimmed" mb="xs">
          {hint}
        </Text>
      )}
      {children}
    </Card>
  );
}

/** Tag "CSV export" for the window: a server stream with a ceiling and a security event; a refusal - as server text. */
function ExportButton({ series }: { readonly series: RawSeriesRef }): JSX.Element {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  const run = async (): Promise<void> => {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      const file = await fetchRawExport(series);
      saveBlob(file.blob, file.fileName ?? 'pi-data.csv');
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Stack gap="xs">
      <Button size="xs" variant="default" loading={busy} onClick={() => void run()} data-pi-export="">
        {t('piData.exportCsv')}
      </Button>
      {error !== null && <ErrorAlert error={error} />}
    </Stack>
  );
}

/**
 * The preset label uses literal `t(...)`: a key from a variable would require an entry in `EndpointCoverageTests.DynamicKeySites`.
 */
function presetLabel(preset: RangePreset): string {
  switch (preset) {
    case '24h':
      return t('piData.range24h');
    case '7d':
      return t('piData.range7d');
    case '30d':
      return t('piData.range30d');
    case '90d':
      return t('piData.range90d');
    case 'year':
      return t('piData.rangeYear');
    case 'lastYear':
      return t('piData.rangeLastYear');
  }
}
