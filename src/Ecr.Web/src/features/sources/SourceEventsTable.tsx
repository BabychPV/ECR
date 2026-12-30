import { Suspense, useEffect, useMemo, useRef, useState, type JSX } from "react";
import {
  Anchor,
  Badge,
  Button,
  Group,
  Loader,
  Select,
  Stack,
  Table,
  Text,
  Title,
} from "@mantine/core";
import { notifications } from "@mantine/notifications";
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "react-router-dom";
import { apiFetch, EcrApiError } from "@/api/client";
import type { DocumentSummary, JobStatus } from "@/api/types";
import { formatDateOnly, formatDateTime, formatNumber, parseDateOnly } from "@/shared/format";
import { useFocusAfterBusy } from '@/shared/a11y/focusHooks';
import { t } from "@/shared/i18n";
import { Banner } from "@/shared/ui/Banner";
import { ConfirmModal } from "@/shared/ui/ConfirmModal";
import { ErrorAlert } from "@/shared/ui/ErrorAlert";
import { FilterInline, FilterRow } from "@/shared/ui/FilterBar";
import { PeriodPicker } from "@/shared/ui/PeriodPicker";
import { periodNameOf } from "@/features/documents/documentPeriod";
import { jobRefetchInterval, outcomeOf } from "@/features/workflow/jobFollow";
import { humanizeJobId } from "@/features/workflow/jobLabel";
import { documentLabel } from "./SourceEventMapsPanel";
import {
  SourceEventStatuses,
  statusColor,
  statusExplanation,
  statusLabel,
} from "./sourceEventStatus";
import {
  fetchSourceEvents,
  syncSourceEvents,
  type SourceEventLinkStatus,
  type SourceEventMap,
  type SourceEventRow,
  type SourceEventsQuery,
} from "./sourceEventsApi";
import { documentHref, SourceEventsKeys } from "./sourceEventsData";
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** Event table page size: the server accepts 1..500. */
export const EventsPageSize = 50;

/**
 * `@mantine/dates` is behind `import()`, as in `CollectionRunsPanel.tsx`: not everyone opens the date range, and the chunk
 * counts toward the sources page budget (`D-132`).
 */
const DateInput = lazyPart(async () => {
  const module = await import("@/shared/dates/DateInputWithStyles");

  return { default: module.DateInput };
}, InlineNotLoaded);

/**
 * Day boundary in UTC: `from` is the start of the chosen day, `to` is the start of the NEXT one (the `toUtc` contract means "earlier").
 *
 * ⚠ Days are UTC, not the project time zone: the zone arrives only with rows, and the filter must be built before the first row.
 * The field label says so directly ("UTC").
 */
export function dayBoundUtc(value: string, next: boolean): string {
  const [year, month, day] = value.split("-").map(Number);

  return new Date(
    Date.UTC(year ?? 1970, (month ?? 1) - 1, (day ?? 1) + (next ? 1 : 0)),
  ).toISOString();
}

/**
 * A moment in the project time zone (the row's `timeZoneId`), in the interface language.
 *
 * ⚠ The server returns both `startLocal` (with offset) and `startUtc`; it is formatted as UTC with the project `timeZone`, so that
 * a browser in any zone shows exactly the site's time. A zone unknown to the browser gets the server's raw local string,
 * not silently the browser's time.
 */
export function formatInZone(
  utc: string | null,
  timeZoneId: string,
  fallback: string | null,
): string {
  if (utc === null) return "";

  try {
    return formatDateTime(utc, {
      dateStyle: "medium",
      timeStyle: "medium",
      timeZone: timeZoneId,
    });
  } catch {
    return fallback ?? utc;
  }
}

/** The same moment in UTC, for the tooltip. */
function formatUtc(utc: string | null): string {
  return utc === null
    ? ""
    : `${formatDateTime(utc, { dateStyle: "medium", timeStyle: "medium", timeZone: "UTC" })} UTC`;
}

/** `422 eventSyncNoMap`: the entity has no active mapping: a "create a mapping" hint, not only a refusal. */
function isNoMap(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.status === 422 &&
    error.problem.extensions2?.["messageKey"] ===
      "err.ECR-INT-0422.eventSyncNoMap"
  );
}

interface Filters {
  readonly mapId: number | null;
  readonly statuses: readonly SourceEventLinkStatus[];
  readonly periodKey: number | null;
  readonly from: string | null;
  readonly to: string | null;
}

const NoFilters: Filters = {
  mapId: null,
  statuses: [],
  periodKey: null,
  from: null,
  to: null,
};

/** Form filters → server query string (without the cursor). */
export function eventsQuery(filters: Filters): SourceEventsQuery {
  return {
    ...(filters.mapId === null ? {} : { mapId: filters.mapId }),
    ...(filters.statuses.length === 0 ? {} : { status: filters.statuses }),
    ...(filters.periodKey === null ? {} : { periodKey: filters.periodKey }),
    ...(filters.from === null
      ? {}
      : { fromUtc: dayBoundUtc(filters.from, false) }),
    ...(filters.to === null ? {} : { toUtc: dayBoundUtc(filters.to, true) }),
    limit: EventsPageSize,
  };
}

function EventRow({ row }: { readonly row: SourceEventRow }): JSX.Element {
  return (
    <Table.Tr data-source-event-row={row.id}>
      <Table.Td>
        {/* ⚠ UTC goes in `title`, not in `Tooltip`: Mantine `Tooltip` here pulled a shared chunk into the entry one and shifted
            the `DocumentPage` budget (248.6 → 253.5 KB, `D-132`). */}
        <Text size="sm" data-event-start="">
          {formatInZone(row.startUtc, row.timeZoneId, row.startLocal)}
        </Text>
        {/* UTC as visible text (not only `title`): reachable from keyboard and touch. */}
        <Text size="xs" c="dimmed" data-event-start-utc="">
          {formatUtc(row.startUtc)}
        </Text>
        {row.endUtc === null ? (
          <Text size="xs" c="dimmed">
            {t("sourceEvents.stillOpen")}
          </Text>
        ) : (
          <>
            <Text size="xs" c="dimmed" data-event-end="">
              {formatInZone(row.endUtc, row.timeZoneId, row.endLocal)}
            </Text>
            <Text size="xs" c="dimmed" data-event-end-utc="">
              {formatUtc(row.endUtc)}
            </Text>
          </>
        )}
      </Table.Td>
      <Table.Td>
        <Text size="sm">{row.eventName ?? row.sourceEventId}</Text>
        {row.primaryElement !== null && (
          <Text size="xs" c="dimmed" ff="monospace" data-event-element="">
            {row.primaryElement}
          </Text>
        )}
      </Table.Td>
      <Table.Td>
        <Badge
          miw="max-content"
          tt="none"
          variant="light"
          color={statusColor(row.status)}
          title={statusExplanation(row.status)}
          data-event-status={row.status}
        >
          {statusLabel(row.status)}
        </Badge>
      </Table.Td>
      <Table.Td>
        <Anchor
          component={Link}
          to={documentHref(row.documentId, row.periodKey)}
          size="sm"
          data-event-document=""
        >
          {row.documentKey}
        </Anchor>
        {row.periodKey !== null && (
          <Text size="xs" c="dimmed">
            {periodNameOf(row.periodKey, row.periodKind)}
          </Text>
        )}
        {/* The row is one of this document: a column of its own pushed the details behind the edge at 1366 (F368). */}
        {row.rowKey !== null && (
          <Text size="xs" ff="monospace" data-event-row-key="">
            {row.rowKey}
          </Text>
        )}
      </Table.Td>
      <Table.Td>
        <Stack gap="xs">
          {row.keptManual.length > 0 && (
            <Group gap="xs" data-event-kept-manual="">
              <Text
                size="xs"
                c="dimmed"
                title={t("sourceEvents.keptManualHint")}
              >
                {t("sourceEvents.keptManual")}
              </Text>
              {row.keptManual.map((column) => (
                <Badge key={column} miw="max-content" tt="none" variant="outline" color="gray" size="sm">
                  {column}
                </Badge>
              ))}
            </Group>
          )}
          {row.unmapped.length > 0 && (
            <Stack gap="xs" data-event-unmapped="">
              <Text size="xs" c="dimmed">
                {t("sourceEvents.unmapped")}
              </Text>
              {row.unmapped.map((item) => (
                <Text
                  key={`${item.column}:${item.value ?? ""}`}
                  size="xs"
                  ff="monospace"
                >
                  {item.column}: {item.value ?? t("sourceEvents.emptyValue")}
                </Text>
              ))}
            </Stack>
          )}
        </Stack>
      </Table.Td>
    </Table.Tr>
  );
}

/**
 * Entity event table (`GET /sources/{id}/source-events`): time in the project zone with UTC in the tooltip, name and
 * primary element, state with explanation, row key `EF-…`, document and period as a link, columns left by
 * the person, and values without a counterpart. Filters: mapping, states, period, date range; then "Show more"
 * by cursor, without a full re-read.
 *
 * ⛔ "Fetch from PI now" only with `Integration.Manage`; without an active mapping the server refuses
 * (`422 eventSyncNoMap`), and here not only the refusal is shown but also the "Create mapping" action.
 */
export function SourceEventsTable({
  sourceEntityId,
  maps,
  documents,
  canManage,
  onCreateMap,
}: {
  readonly sourceEntityId: number;
  readonly maps: readonly SourceEventMap[];
  readonly documents: readonly DocumentSummary[];
  readonly canManage: boolean;
  readonly onCreateMap: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [filters, setFilters] = useState<Filters>(NoFilters);
  const query = useMemo(() => eventsQuery(filters), [filters]);

  const events = useInfiniteQuery({
    queryKey: SourceEventsKeys.events(sourceEntityId, query),
    queryFn: ({ pageParam }) =>
      fetchSourceEvents(
        sourceEntityId,
        pageParam === null ? query : { ...query, cursor: pageParam },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor,
  });

  /*
   * ⚠ L9-20: `202` means the job is only queued, the sync has not written anything yet. The list
   * is re-read ONCE per job, on its `Succeeded` (the same approach as
   * `useConsistencyRun`), not on the enqueue response.
   */
  const [syncJobId, setSyncJobId] = useState<string | null>(null);
  const syncJob = useQuery({
    queryKey: ["job", syncJobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(syncJobId ?? "")}`),
    enabled: syncJobId !== null,
    refetchInterval: (q) => jobRefetchInterval(q),
    retry: false,
  });
  const syncOutcome = syncJobId === null ? null : outcomeOf(syncJob.data?.state, syncJob.isError);
  const syncReported = useRef<string | null>(null);

  useEffect(() => {
    if (syncJobId === null || syncOutcome !== "succeeded" || syncReported.current === syncJobId) return;

    syncReported.current = syncJobId;
    void queryClient.invalidateQueries({ queryKey: SourceEventsKeys.eventsOf(sourceEntityId) });
  }, [syncJobId, syncOutcome, queryClient, sourceEntityId]);

  const sync = useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in the render: without `handled` the grid would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: () => syncSourceEvents(sourceEntityId),
    onSuccess: (accepted) => {
      setSyncJobId(accepted.jobId);
      notifications.show({
        message: t("sourceEvents.syncQueued", {
          job: humanizeJobId(accepted.jobId),
        }),
      });
    },
  });

  /*
   * ⛔ D-464: the run did NOT delete events that disappeared from PI, because there are more than the "full reconciliation" limit (`eventRemovalBlocked`
   * of the finished job): the person sees how many and what the limit is, and "Confirm removal" enqueues the same sync with
   * `confirmRemoval` (the same right, the trace is in the log). Without confirmation the server deletes nothing.
   */
  const removalBlocked =
    syncOutcome === "succeeded" ? (syncJob.data?.eventRemovalBlocked ?? null) : null;
  // ✎ Audit 31.10 (G3): exactly what was shown is confirmed: mappings and candidates; without a list (an old summary), nothing.
  const shownBlocks = removalBlocked?.perMap ?? [];
  // The summary may have no room for all mappings: the button confirms those it names, the next run asks about the others.
  const shownCount = shownBlocks.reduce((sum, block) => sum + block.candidates, 0);
  const moreMaps = shownBlocks.length === 0 ? 0 : (removalBlocked?.maps ?? 0) - shownBlocks.length;
  const [confirming, setConfirming] = useState(false);
  const confirmRemoval = useMutation({
    meta: { handled: true },
    mutationFn: () => syncSourceEvents(sourceEntityId, shownBlocks),
    onSuccess: (accepted) => {
      setConfirming(false);
      setSyncJobId(accepted.jobId);
      notifications.show({
        message: t("sourceEvents.removalConfirmQueued", {
          job: humanizeJobId(accepted.jobId),
        }),
      });
    },
  });

  // ⚠ "Fetch from PI now" is `loading` (= `disabled`) for the request duration: focus returns to the button.
  const syncFocus = useFocusAfterBusy(sync.isPending);

  const rows = events.data?.pages.flatMap((page) => page.items) ?? [];
  const total = events.data?.pages[0]?.totalCount ?? null;

  const mapOptions = maps.map((map) => ({
    value: String(map.id),
    label: t("sourceEvents.mapOption", {
      id: map.id,
      document: documentLabel(documents, map.documentId),
    }),
  }));

  return (
    <Stack gap="xs" data-source-events="">
      <Group justify="space-between">
        <Title order={4}>{t("sourceEvents.title")}</Title>
        {canManage && (
          <Button
            ref={syncFocus.ref}
            loading={sync.isPending}
            onClick={() => {
              syncFocus.arm();
              sync.mutate();
            }}
            data-source-events-sync=""
          >
            {t("sourceEvents.syncNow")}
          </Button>
        )}
      </Group>

      {canManage && removalBlocked !== null && (
        <Banner
          tone="warning"
          title={t("sourceEvents.removalBlockedTitle")}
          text={[
            // F373: something was confirmed before, and this is why it is asked again.
            ...(removalBlocked.changed === true ? [t("sourceEvents.removalChanged")] : []),
            ...(removalBlocked.withoutRows === true ? [t("sourceEvents.removalWithoutRows")] : []),
            ...(removalBlocked.notConfirmed === true ? [t("sourceEvents.removalNotConfirmed")] : []),
            t("sourceEvents.removalBlockedText", {
              count: formatNumber(removalBlocked.candidates),
              limit: formatNumber(removalBlocked.limit),
              linked: formatNumber(removalBlocked.linked),
            }),
            ...(moreMaps > 0 ? [t("sourceEvents.removalMore", { count: formatNumber(moreMaps) })] : []),
          ].join(" ")}
          actions={
            shownBlocks.length > 0
              ? [
                  {
                    label: t("sourceEvents.removalConfirmAction", {
                      count: formatNumber(shownCount),
                    }),
                    onClick: () => setConfirming(true),
                  },
                ]
              : []
          }
          testId="source-events-removal-blocked"
        />
      )}

      {confirmRemoval.error !== null && <ErrorAlert error={confirmRemoval.error} />}

      {canManage && removalBlocked !== null && (
        <ConfirmModal
          opened={confirming}
          title={t("sourceEvents.removalConfirmTitle", {
            count: formatNumber(shownCount),
          })}
          text={t("sourceEvents.removalConfirmText")}
          verb={t("sourceEvents.removalConfirmVerb")}
          isPending={confirmRemoval.isPending}
          onConfirm={() => confirmRemoval.mutate()}
          onClose={() => setConfirming(false)}
        />
      )}

      {sync.error !== null && (
        <Stack gap="xs" data-source-events-sync-error="">
          <ErrorAlert error={sync.error} />
          {isNoMap(sync.error) && (
            <Group gap="xs">
              <Text size="sm">{t("sourceEvents.syncNoMapHint")}</Text>
              <Button
                variant="default"
                onClick={onCreateMap}
                data-source-events-sync-create-map=""
              >
                {t("sourceEvents.mapCreate")}
              </Button>
            </Group>
          )}
        </Stack>
      )}

      <FilterRow gap="sm" data-source-events-filters="">
        <Select
          size="xs"
          miw={200}
          label={t("sourceEvents.filterMap")}
          placeholder={t("sourceEvents.filterAll")}
          data={mapOptions}
          value={filters.mapId === null ? null : String(filters.mapId)}
          clearable
          onChange={(value) =>
            setFilters({
              ...filters,
              mapId: value === null ? null : Number(value),
            })
          }
          data-source-events-filter-map=""
        />
        <Stack gap="xs" maw="100%" data-source-events-filter-status="">
          <Text size="xs" fw={500}>
            {t("sourceEvents.filterStatus")}
          </Text>
          {/* ⚠ Toggle buttons, not `MultiSelect`: that pulls the shared combobox chunk into the entry chunk and
              shifts the `DocumentPage` budget (248.6 → 253.5 KB, `D-132`). */}
          {/* ⚠ Buttons are shorter than the field: a box of the field's height centers them on
              its line, not on the bottom edge (`FilterInline`). Eight states in Russian are wider than the page at 1366: they take a
              second line, and the box grows with them (F367). */}
          <FilterInline
            gap="xs"
            wrap="wrap"
            role="group"
            aria-label={t("sourceEvents.filterStatus")}
          >
            {SourceEventStatuses.map((status) => {
              const on = filters.statuses.includes(status);

              return (
                <Button
                  key={status}
                  size="xs"
                  variant={on ? "filled" : "default"}
                  aria-pressed={on}
                  onClick={() =>
                    setFilters({
                      ...filters,
                      statuses: on
                        ? filters.statuses.filter((item) => item !== status)
                        : [...filters.statuses, status],
                    })
                  }
                  data-source-events-filter-status-option={status}
                >
                  {statusLabel(status)}
                </Button>
              );
            })}
          </FilterInline>
        </Stack>
        <PeriodPicker
          size="xs"
          label={t("sourceEvents.filterPeriod")}
          value={filters.periodKey}
          onChange={(value) => setFilters({ ...filters, periodKey: value })}
        />
        <Suspense fallback={null}>
          <DateInput
            size="xs"
            miw={150}
            label={t("sourceEvents.filterFromUtc")}
            clearable
            value={parseDateOnly(filters.from)}
            onChange={(next) =>
              setFilters({
                ...filters,
                from: formatDateOnly(next),
              })
            }
          />
          <DateInput
            size="xs"
            miw={150}
            label={t("sourceEvents.filterToUtc")}
            clearable
            value={parseDateOnly(filters.to)}
            onChange={(next) =>
              setFilters({
                ...filters,
                to: formatDateOnly(next),
              })
            }
          />
        </Suspense>
      </FilterRow>

      {events.isError && (
        <ErrorAlert
          error={events.error}
          onRetry={() => void events.refetch()}
        />
      )}

      {/* ⛔ ФВ-14.25: the first page in flight is loading, not an empty space under the filters ("no events"). */}
      {events.isPending && <Loader size="sm" />}

      {total !== null && (
        // ⚠ `role="status"`: after a filter change the reader hears the new count, not silence.
        <Text size="xs" c="dimmed" role="status" data-source-events-total={total}>
          {t("sourceEvents.total", { count: formatNumber(total) })}
        </Text>
      )}

      {events.isSuccess && rows.length === 0 && (
        <Text size="sm" c="dimmed" data-source-events-empty="">
          {t("sourceEvents.empty")}
        </Text>
      )}

      {rows.length > 0 && (
        <Table.ScrollContainer minWidth={760}>
          <Table data-source-events-table="" aria-label={t('sourceEvents.title')}>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t("sourceEvents.colTime")}</Table.Th>
                <Table.Th>{t("sourceEvents.colName")}</Table.Th>
                <Table.Th>{t("sourceEvents.colStatus")}</Table.Th>
                <Table.Th>{`${t("sourceEvents.colDocument")} · ${t("sourceEvents.colRowKey")}`}</Table.Th>
                <Table.Th>{t("sourceEvents.colDetails")}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {rows.map((row) => (
                <EventRow key={row.id} row={row} />
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      {events.hasNextPage && (
        <Group justify="center">
          <Button
            variant="default"
            loading={events.isFetchingNextPage}
            onClick={() => void events.fetchNextPage()}
            data-source-events-more=""
          >
            {t("sourceEvents.showMore")}
          </Button>
        </Group>
      )}
    </Stack>
  );
}
