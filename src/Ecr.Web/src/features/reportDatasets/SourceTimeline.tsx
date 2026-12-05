import type { JSX } from 'react';
import { Box, Group, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { DatasetSpec, TimelineIssue } from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { timelineLayout } from './timelineLayout';

/** `202607` → `2026-07`; межі немає — тире. */
function monthText(yearMonth: number | null | undefined): string {
  if (yearMonth === null || yearMonth === undefined) {
    return '—';
  }

  return `${String(Math.floor(yearMonth / 100))}-${String(yearMonth % 100).padStart(2, '0')}`;
}

function percent(share: number): string {
  return `${String(Math.round(share * 10000) / 100)}%`;
}

/**
 * Смуга часу джерел: кожне джерело — смуга на спільній осі місяців, тож дірку чи перетин меж видно оком. Лише показ:
 * межі правляться полями таблиці джерел поруч, а текст зауважень лишається в її рядках (смуга — не єдиний носій).
 */
export function SourceTimeline({
  spec,
  issues,
}: {
  readonly spec: DatasetSpec;
  readonly issues: readonly TimelineIssue[];
}): JSX.Element | null {
  const layout = timelineLayout(spec);
  if (layout === null) {
    return null;
  }

  const ranges = spec.sources
    .map((source, index) => `${sourceTitle(spec, index + 1)}: ${monthText(source.fromYearMonth)} … ${monthText(source.toYearMonth)}`)
    .join('; ');

  return (
    <Stack gap="xs" role="img" aria-label={t('reportDatasets.timeline.label', { ranges })} data-dataset-timeline="">
      {layout.bars.map((bar) => {
        const kinds = issues.filter((issue) => issue.source === bar.ordinal).map((issue) => issue.kind);
        const color = kinds.includes('overlap') || kinds.includes('open') ? 'statusError' : kinds.includes('gap') ? 'statusWarning' : null;
        const fill = color === null ? 'var(--mantine-primary-color-filled)' : `var(--mantine-color-${color}-filled)`;
        return (
          <Group key={bar.ordinal} gap="xs" wrap="nowrap" data-timeline-source={bar.ordinal}>
            <Text size="xs" w={160} truncate="end" aria-hidden="true">
              {sourceTitle(spec, bar.ordinal)}
            </Text>
            <Box pos="relative" h={12} flex={1} bg="var(--mantine-color-default-border)" style={{ borderRadius: 6 }}>
              <Box
                pos="absolute"
                top={0}
                h={12}
                data-timeline-bar=""
                left={percent(bar.left)}
                w={percent(bar.width)}
                bg={fill}
                style={{
                  // Відкритий бік — без заокруглення: смуга «йде далі» за край осі.
                  borderRadius: `${bar.openStart ? '0' : '6px'} ${bar.openEnd ? '0' : '6px'} ${bar.openEnd ? '0' : '6px'} ${bar.openStart ? '0' : '6px'}`,
                }}
              />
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
