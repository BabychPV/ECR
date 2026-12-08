import { useState, type JSX } from 'react';
import { Alert, Button, Group, Modal, Select, SimpleGrid, Stack } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { automapSource, fetchSourceColumns } from './api';
import { addSource, addSuccessor, isYearMonth, newSource, type DatasetSpec, type SourceRef } from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { monthError } from './monthError';
import { EmptySourcePick, SourceTablePicker, type SourcePick } from './SourceTablePicker';
import { YearMonthInput } from './YearMonthInput';

function refOf(pick: SourcePick): SourceRef | null {
  return pick.templateCode !== null && pick.sheetCode !== null && pick.tableCode !== null
    ? { templateCode: pick.templateCode, sheetCode: pick.sheetCode, tableCode: pick.tableCode, shape: pick.shape }
    : null;
}

/**
 * Додавання джерела: таблиця шаблону, за бажанням — «продовжує джерело N з місяця»; тоді попередник закривається
 * місяцем раніше. Колонки набору мапляться автоматично (той самий код → перейменування → схожа назва); пропозиції
 * одразу стають відповідностями, решта клітинок лишається незаповненою і видна в матриці.
 */
export function AddSourceModal({
  spec,
  opened,
  onClose,
  onAdd,
}: {
  readonly spec: DatasetSpec;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onAdd: (next: DatasetSpec) => void;
}): JSX.Element {
  // Діалог монтується вже відкритим і зникає з дерева при закритті: фокус повертає цей хук, не `returnFocus` Mantine.
  useRestoreFocus(opened);
  const [pick, setPick] = useState<SourcePick>(EmptySourcePick);
  const [previous, setPrevious] = useState<number | null>(null);
  const [from, setFrom] = useState<number | null>(null);
  const [viewMissing, setViewMissing] = useState<string | null>(null);
  const ref = refOf(pick);

  const add = useMutation({
    mutationFn: async (): Promise<DatasetSpec | null> => {
      if (ref === null) {
        return null;
      }

      const schema = await fetchSourceColumns(ref);
      if (!schema.exists) {
        setViewMissing(schema.viewName);
        return null;
      }

      const proposals = spec.columns.length === 0 ? [] : (await automapSource({ ...ref, columns: spec.columns })).proposals;
      return previous !== null && from !== null
        ? addSuccessor(spec, previous, newSource(ref), from, proposals)
        : addSource(spec, newSource(ref), proposals);
    },
    onSuccess: (next) => {
      if (next === null) {
        return;
      }

      onAdd(next);
      onClose();
    },
    onError: showApiError,
  });
  const addLoading = usePendingLoading(add.isPending);

  const needed: string[] = [];
  // Перелік називає те, що справді не вибрано, підписами тих самих полів, що над ними.
  if (pick.templateCode === null) {
    needed.push(t('reportDatasets.pick.template'));
  }

  if (pick.sheetCode === null) {
    needed.push(t('reportDatasets.pick.sheet'));
  }

  if (pick.tableCode === null) {
    needed.push(t('reportDatasets.pick.table'));
  }

  if (previous !== null && (from === null || !isYearMonth(from))) {
    needed.push(t('reportDatasets.sources.from'));
  }

  return (
    <Modal opened={opened} onClose={onClose} returnFocus={false} title={t('reportDatasets.sources.addTitle')} size="lg">
      <Stack gap="sm">
        <SourceTablePicker
          value={pick}
          onChange={(next) => {
            setPick(next);
            setViewMissing(null);
          }}
        />

        {spec.sources.length > 0 && (
          <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
            <Select
              label={t('reportDatasets.sources.succeeds')}
              description={t('reportDatasets.sources.succeedsHint')}
              inputWrapperOrder={['label', 'input', 'description', 'error']}
              clearable
              data={spec.sources.map((_, index) => ({ value: String(index + 1), label: sourceTitle(spec, index + 1) }))}
              value={previous === null ? null : String(previous)}
              onChange={(value) => setPrevious(value === null ? null : Number(value))}
            />
            <YearMonthInput
              label={t('reportDatasets.sources.from')}
              description={t('reportDatasets.sources.monthHint')}
              inputWrapperOrder={['label', 'input', 'description', 'error']}
              disabled={previous === null}
              value={from}
              error={monthError(from)}
              onChange={(value) => setFrom(value)}
            />
          </SimpleGrid>
        )}

        {viewMissing !== null && (
          <Alert color="statusWarning" title={t('reportDatasets.create.viewMissingTitle')}>
            {t('reportDatasets.create.viewMissing', { view: `rpt.${viewMissing}` })}
          </Alert>
        )}

        <StillNeeded fields={needed} />

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={needed.length > 0}
            loading={addLoading}
            onClick={() => {
              if (!opened || add.isPending) {
                return;
              }

              add.mutate();
            }}
          >
            {t('reportDatasets.sources.add')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
