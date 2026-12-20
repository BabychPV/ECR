import { memo, useState, type JSX } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { allChecked, checkedInOrder, NoChecked, type CheckedColumns } from './columnChecks';
import type { ColumnShift, DatasetSpec } from './draftModel';
import { useStoreValue, type ValueStore } from './valueStore';

export interface RemovedNotice {
  readonly count: number;
  readonly onUndo: () => void;
}

interface Props {
  readonly checks: ValueStore<CheckedColumns>;
  readonly spec: ValueStore<DatasetSpec>;
  readonly onRemove: (codes: readonly string[]) => void;
  readonly onMove: ((codes: readonly string[], shift: ColumnShift) => void) | undefined;
  readonly removed: RemovedNotice | null;
}


/**
 * Bulk actions panel over dataset columns: a counter of selected, «select all / clear selection», move, delete (with
 * one confirmation) and «Undo» after deletion. Subscribed only to the number of selected items and columns, so a selection change
 * does not redraw the matrix.
 */
export const ColumnBulkBar = memo(function ColumnBulkBar({ checks, spec, onRemove, onMove, removed }: Props): JSX.Element {
  const count = useStoreValue(checks, (value) => value.size);
  const total = useStoreValue(spec, (value) => value.columns.length);
  const [confirming, setConfirming] = useState(false);

  const shifts: readonly { readonly shift: ColumnShift; readonly label: string }[] = [
    { shift: 'start', label: t('reportDatasets.matrix.bulkToStart') },
    { shift: 'up', label: t('reportDatasets.matrix.bulkUp') },
    { shift: 'down', label: t('reportDatasets.matrix.bulkDown') },
    { shift: 'end', label: t('reportDatasets.matrix.bulkToEnd') },
  ];
  const picked = (): string[] => checkedInOrder(checks.get(), spec.get().columns);

  return (
    <Stack gap="xs" data-matrix-bulk="">
      <Group gap="xs" role="group" aria-label={t('reportDatasets.matrix.bulkBar')}>
        <Text size="sm" role="status" data-matrix-checked-count="" style={{ minWidth: '12rem' }}>
          {count > 0 ? t('reportDatasets.matrix.checkedCount', { count, total }) : t('reportDatasets.matrix.checkedNone')}
        </Text>
        <Button size="xs" variant="default" disabled={total === 0 || count === total} onClick={() => checks.set(allChecked(spec.get().columns))}>
          {t('reportDatasets.matrix.selectAll')}
        </Button>
        <Button size="xs" variant="default" disabled={count === 0} onClick={() => checks.set(NoChecked)}>
          {t('reportDatasets.matrix.clearSelection')}
        </Button>
        {onMove !== undefined &&
          shifts.map((item) => (
            <Button key={item.shift} size="xs" variant="default" disabled={count === 0} onClick={() => onMove(picked(), item.shift)}>
              {item.label}
            </Button>
          ))}
        <Button size="xs" variant="light" color="statusError" disabled={count === 0} onClick={() => setConfirming(true)}>
          {t('reportDatasets.matrix.bulkRemove', { count })}
        </Button>
      </Group>
      {removed !== null && (
        <Group gap="xs" role="status" data-matrix-removed="">
          <Text size="sm">{t('reportDatasets.matrix.removedNotice', { count: removed.count })}</Text>
          <Button size="xs" variant="default" onClick={removed.onUndo}>
            {t('reportDatasets.matrix.undo')}
          </Button>
        </Group>
      )}
      <ConfirmModal
        opened={confirming}
        title={t('reportDatasets.matrix.bulkRemoveTitle', { count })}
        text={t('reportDatasets.matrix.bulkRemoveText')}
        consequences={[{ text: t('reportDatasets.matrix.bulkRemoveNote'), note: true }]}
        verb={t('reportDatasets.matrix.bulkRemoveVerb', { count })}
        onClose={() => setConfirming(false)}
        onConfirm={() => {
          const codes = picked();
          setConfirming(false);
          checks.set(NoChecked);
          if (codes.length > 0) {
            onRemove(codes);
          }
        }}
      />
    </Stack>
  );
});
