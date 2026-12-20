import { useRef, useState, type JSX, type PointerEvent } from 'react';
import { Box, Group, Stack, Text, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { DatasetSpec, TimelineIssue } from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { monthAtShare, monthIndex, timelineLayout, yearMonthAt, type TimelineAxis } from './timelineLayout';

/** `202607` → `2026-07`; no bound — a dash. */
function monthText(yearMonth: number | null | undefined): string {
  if (yearMonth === null || yearMonth === undefined) {
    return '—';
  }

  return `${String(Math.floor(yearMonth / 100))}-${String(yearMonth % 100).padStart(2, '0')}`;
}

function percent(share: number): string {
  return `${String(Math.round(share * 10000) / 100)}%`;
}

type Edge = 'from' | 'to';

/**
 * Sources timeline: each source is a segment on a shared month axis, so a gap or an overlap of bounds is visible to the eye. A click on a
 * segment selects the source column in the matrix. A named bound can be dragged by the mouse at the segment edge; from the keyboard the bounds
 * are edited by the fields of the source table nearby, and the text of remarks stays in its rows (the timeline is not the only carrier).
 */
export function SourceTimeline({
  spec,
  issues,
  readOnly = true,
  picked = null,
  onPick,
  onBoundary,
}: {
  readonly spec: DatasetSpec;
  readonly issues: readonly TimelineIssue[];
  readonly readOnly?: boolean;
  /** The source selected by a click on a segment. */
  readonly picked?: number | null;
  readonly onPick?: (ordinal: number) => void;
  /** The new bound after dragging a segment edge. */
  readonly onBoundary?: (ordinal: number, edge: Edge, yearMonth: number) => void;
}): JSX.Element | null {
  // The axis stands still during dragging: otherwise it would shrink under the cursor together with the bound.
  const [axis, setAxis] = useState<TimelineAxis | null>(null);
  const tracks = useRef(new Map<number, HTMLDivElement>());
  const layout = timelineLayout(spec, axis ?? undefined);
  if (layout === null) {
    return null;
  }

  const ranges = spec.sources
    .map((source, index) => `${sourceTitle(spec, index + 1)}: ${monthText(source.fromYearMonth)} … ${monthText(source.toYearMonth)}`)
    .join('; ');

  const drag = (event: PointerEvent<HTMLElement>, ordinal: number, edge: Edge): void => {
    const track = tracks.current.get(ordinal);
    const source = spec.sources[ordinal - 1];
    if (axis === null || !track || !source || !event.currentTarget.hasPointerCapture(event.pointerId)) {
      return;
    }

    const box = track.getBoundingClientRect();
    if (box.width <= 0) {
      return;
    }

    const month = monthAtShare(axis, (event.clientX - box.left) / box.width);
    // The «to» month is inside the bound: the segment edge is the start of the next month.
    let next = edge === 'from' ? month : month - 1;
    const other = edge === 'from' ? source.toYearMonth : source.fromYearMonth;
    if (other !== null && other !== undefined) {
      next = edge === 'from' ? Math.min(next, monthIndex(other)) : Math.max(next, monthIndex(other));
    }

    const yearMonth = yearMonthAt(next);
    if (yearMonth !== (edge === 'from' ? source.fromYearMonth : source.toYearMonth)) {
      onBoundary?.(ordinal, edge, yearMonth);
    }
  };

  const handle = (ordinal: number, edge: Edge, share: number): JSX.Element => (
    <Box
      pos="absolute"
      top={0}
      h={24}
      w={12}
      left={`calc(${percent(share)} - 6px)`}
      aria-hidden="true"
      data-timeline-handle={edge}
      style={{ cursor: 'ew-resize', touchAction: 'none' }}
      onPointerDown={(event) => {
        event.preventDefault();
        event.currentTarget.setPointerCapture(event.pointerId);
        setAxis({ first: layout.first, span: layout.span });
      }}
      onPointerMove={(event) => drag(event, ordinal, edge)}
      onPointerUp={() => setAxis(null)}
      onPointerCancel={() => setAxis(null)}
    />
  );

  return (
    <Stack gap="xs" role="group" aria-label={t('reportDatasets.timeline.label', { ranges })} data-dataset-timeline="">
      {layout.bars.map((bar) => {
        const source = spec.sources[bar.ordinal - 1];
        const kinds = issues.filter((issue) => issue.source === bar.ordinal).map((issue) => issue.kind);
        const color = kinds.includes('overlap') || kinds.includes('open') ? 'statusError' : kinds.includes('gap') ? 'statusWarning' : null;
        const fill = color === null ? 'var(--mantine-primary-color-filled)' : `var(--mantine-color-${color}-filled)`;
        const title = `${sourceTitle(spec, bar.ordinal)}: ${monthText(source?.fromYearMonth)} … ${monthText(source?.toYearMonth)}`;
        const isPicked = picked === bar.ordinal;
        return (
          <Group key={bar.ordinal} gap="xs" wrap="nowrap" data-timeline-source={bar.ordinal}>
            <Text size="xs" w={160} truncate="end" aria-hidden="true">
              {sourceTitle(spec, bar.ordinal)}
            </Text>
            <Box
              pos="relative"
              h={24}
              flex={1}
              bg={isPicked ? 'var(--mantine-primary-color-light)' : 'var(--mantine-color-default-border)'}
              style={{ borderRadius: 6 }}
              ref={(node: HTMLDivElement | null) => {
                if (node === null) {
                  tracks.current.delete(bar.ordinal);
                } else {
                  tracks.current.set(bar.ordinal, node);
                }
              }}
            >
              <UnstyledButton
                pos="absolute"
                top={0}
                h={24}
                w="100%"
                aria-label={title}
                aria-pressed={isPicked}
                data-timeline-pick=""
                onClick={() => onPick?.(bar.ordinal)}
              />
              <Box
                pos="absolute"
                top={4}
                h={16}
                data-timeline-bar=""
                left={percent(bar.left)}
                w={percent(bar.width)}
                bg={fill}
                style={{
                  pointerEvents: 'none',
                  // An open side has no rounding: the segment «goes on» past the axis edge.
                  borderRadius: `${bar.openStart ? '0' : '6px'} ${bar.openEnd ? '0' : '6px'} ${bar.openEnd ? '0' : '6px'} ${bar.openStart ? '0' : '6px'}`,
                }}
              />
              {!readOnly && onBoundary !== undefined && !bar.openStart && handle(bar.ordinal, 'from', bar.left)}
              {!readOnly && onBoundary !== undefined && !bar.openEnd && handle(bar.ordinal, 'to', bar.left + bar.width)}
            </Box>
          </Group>
        );
      })}
      <Group gap="xs" wrap="nowrap" aria-hidden="true">
        <Box w={160} />
        <Box pos="relative" h={16} flex={1}>
          {layout.ticks.map((tick) => (
            <Text key={tick.year} size="xs" pos="absolute" top={0} left={percent(tick.left)}>
              {tick.year}
            </Text>
          ))}
        </Box>
      </Group>
    </Stack>
  );
}
