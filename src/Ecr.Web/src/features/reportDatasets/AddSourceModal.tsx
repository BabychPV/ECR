import { useState, type JSX } from 'react';
import { Alert, Button, Group, Modal, Select, SimpleGrid, Stack } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { automapSource, sourceSchemaQuery } from './api';
import { addSource, addSuccessor, isBaseShape, isYearMonth, sameNameProposals, type DatasetSpec } from './draftModel';
import { sourceTitle } from './MappingMatrix';
import { monthError } from './monthError';
import { EmptySourcePick, pickMissing, pickRef, pickSource, SourceTablePicker, type SourcePick } from './SourceTablePicker';
import { YearMonthInput } from './YearMonthInput';

/**
 * Adding a source: a template table, optionally — «continues source N from month»; then the predecessor is closed
 * a month earlier. Dataset columns are mapped automatically (same code → rename → similar name); suggestions
 * immediately become mappings, the rest of the cells stay unfilled and visible in the matrix.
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
  // The dialog is mounted already open and disappears from the tree on close: focus is returned by this hook, not Mantine's `returnFocus`.
  useRestoreFocus(opened);
  const [pick, setPick] = useState<SourcePick>(EmptySourcePick);
  const [previous, setPrevious] = useState<number | null>(null);
  const [from, setFrom] = useState<number | null>(null);
  const [viewMissing, setViewMissing] = useState<string | null>(null);
  const ref = pickRef(pick);
  const source = pickSource(pick);
  const isBase = isBaseShape(pick.shape);

  const add = useMutation({
    mutationFn: async (): Promise<DatasetSpec | null> => {
      if (source === null) {
        return null;
      }

      const schema = await sourceSchemaQuery(source).queryFn();
      if (!schema.exists) {
        setViewMissing(schema.viewName);
        return null;
      }

      const proposals =
        spec.columns.length === 0
          ? []
          : ref === null
            ? sameNameProposals(spec, schema)
            : (await automapSource({ ...ref, columns: spec.columns })).proposals;
      return !isBase && previous !== null && from !== null
        ? addSuccessor(spec, previous, source, from, proposals)
        : addSource(spec, source, proposals);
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

  // The list names what is really not selected, with the labels of the same fields as above them.
  const needed: string[] = pickMissing(pick);

  if (!isBase && previous !== null && (from === null || !isYearMonth(from))) {
    needed.push(t('reportDatasets.sources.from'));
  }

  return (
    <Modal opened={opened} onClose={onClose} returnFocus={false} title={t('reportDatasets.sources.addTitle')} size={980}>
      <Stack gap="sm">
        <SourceTablePicker
          value={pick}
          onChange={(next) => {
            setPick(next);
            setViewMissing(null);
          }}
        />

        {!isBase && spec.sources.length > 0 && (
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
            {pick.shape === 'CalcSubject'
              ? t('reportDatasets.create.calcViewMissing', { view: `rpt.${viewMissing}` })
              : isBase
                ? t(pick.shape === 'GasComposition' ? 'rds.check.gasMissing' : 'reportDatasets.base.viewMissing')
                : t('reportDatasets.create.viewMissing', { view: `rpt.${viewMissing}` })}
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
