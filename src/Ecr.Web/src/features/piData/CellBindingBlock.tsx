import type { JSX } from 'react';
import { Badge, Box, Group, Stack, Text } from '@mantine/core';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import type { CellBindingView } from './api';
import { exactDecimal } from './RawPointsTable';
import { overrideReasonText } from './overrideReason';
import { windowText } from './cellSourceRange';

/**
 * ✎ D-603 step 9: cell binding to PI in «Where this value comes from» — the window span in the project time zone, aggregation, the PI value
 * next to the cell value and a «manual value instead of PI» mark with reason, author and time.
 *
 * ⚠ Computes nothing itself: the window bounds (`localFrom`/`localTo`) come from the server by the same rule as the sync (`CellWindowRule`).
 */
export function CellBindingBlock({
  binding,
  unit,
}: {
  readonly binding: CellBindingView;
  readonly unit: string | null | undefined;
}): JSX.Element {
  const periodName = usePeriodName();

  return (
    <Box data-cell-binding={String(binding.bindingId)}>
      <Group gap="xs" mb="xs">
        <Text size="sm" fw={500}>
          {t('cellSource.binding')}
        </Text>
        {binding.override !== null && (
          <Badge size="xs" color="statusWarning" variant="light" data-cell-binding-override="">
            {t('cellSource.manualOverride')}
          </Badge>
        )}
      </Group>
      <KeyValue items={bindingItems(binding, unit)} />
      {binding.closedMonth != null && (
        <Text size="sm" mt="xs" data-cell-binding-closed-month="">
          {t('cellSource.yearMonthClosed', { month: periodName(binding.closedMonth) })}
        </Text>
      )}
    </Box>
  );
}

function bindingItems(binding: CellBindingView, unit: string | null | undefined): KeyValueItem[] {
  const suffix = unit == null ? '' : ` ${unit}`;
  const window = windowText(binding.localFrom, binding.localTo);
  const items: KeyValueItem[] = [
    {
      label: t('cellSource.window'),
      value: (
        <Text size="sm" data-cell-binding-window="">
          {window === null ? t('cellSource.noWindow') : t('cellSource.bindingWindow', { from: window.from, to: window.to })}
        </Text>
      ),
    },
    {
      label: t('cellSource.aggregation'),
      value: binding.isStep ? `${binding.aggregation} · ${t('cellSource.bindingStep')}` : binding.aggregation,
    },
    {
      label: t('cellSource.piValue'),
      value:
        binding.pointCount === null ? (
          <Text size="sm" c="dimmed">
            {t('cellSource.piNotFolded')}
          </Text>
        ) : (
          <Stack gap="xs">
            <Text size="sm" ff="monospace" data-cell-binding-pi="">
              {binding.piValue === null ? '—' : `${exactDecimal(binding.piValue)}${suffix}`}
            </Text>
            <Text size="xs" c="dimmed">
              {t('cellSource.piCoverage', {
                percent: binding.percentGood === null ? '—' : exactDecimal(binding.percentGood),
                points: binding.pointCount,
              })}
            </Text>
          </Stack>
        ),
    },
    {
      label: t('cellSource.cellValue'),
      value: (
        <Text size="sm" ff="monospace" data-cell-binding-cell="">
          {binding.cellValue === null ? '—' : `${exactDecimal(binding.cellValue)}${suffix}`}
        </Text>
      ),
    },
  ];

  if (binding.override !== null) {
    items.push(
      { label: t('cellSource.overrideReason'), value: overrideReasonText(binding.override.reason) },
      {
        label: t('cellSource.overrideBy'),
        value: (
          <Text size="sm">
            {binding.override.setBy ?? '—'} · <Timestamp value={binding.override.setAt} />
          </Text>
        ),
      },
    );
  }

  return items;
}
