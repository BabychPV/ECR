import type { JSX } from 'react';
import { Badge, Box, Group, Stack, Text } from '@mantine/core';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import type { CellBindingView } from './api';
import { exactDecimal } from './RawPointsTable';
import { windowText } from './cellSourceRange';

/**
 * ✎ D-603 крок 9: прив'язка комірки до PI у «Звідки це значення» — проміжок вікна в поясі проєкту, згортка, значення PI
 * поруч зі значенням комірки і позначка «ручне значення замість PI» з причиною, автором і часом.
 *
 * ⚠ Нічого не рахує сам: межі вікна (`localFrom`/`localTo`) дав сервер тим самим правилом, що й синк (`CellWindowRule`).
 */
export function CellBindingBlock({
  binding,
  unit,
}: {
  readonly binding: CellBindingView;
  readonly unit: string | null | undefined;
}): JSX.Element {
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
      { label: t('cellSource.overrideReason'), value: binding.override.reason },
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
