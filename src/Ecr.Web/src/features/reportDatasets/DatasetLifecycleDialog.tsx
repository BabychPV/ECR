import { useState, type JSX } from 'react';
import { Alert, Button, Group, List, Modal, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { showApiError, showDone } from '@/shared/ui/notify';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { archiveReportDataset, DatasetConflictCode, deleteReportDataset, type ReportDatasetListItem } from './api';

/** Database objects that read the view (409 `inUse`); empty — the refusal has another cause. */
export function dependantsOf(error: unknown): string[] {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== DatasetConflictCode) {
    return [];
  }

  const list = error.problem.extensions2?.['dependants'];
  return Array.isArray(list) ? list.filter((item): item is string => typeof item === 'string') : [];
}

/**
 * Deletion (the dataset was never published) or archive (published) of a dataset. Deletion — a confirmation; archive — also a
 * reason for the journal. If other database objects read the view, the dialog stays open and names them: nothing has changed.
 */
export function DatasetLifecycleDialog({
  dataset,
  mode,
  onClose,
}: {
  readonly dataset: ReportDatasetListItem;
  readonly mode: 'delete' | 'archive';
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [dependants, setDependants] = useState<string[]>([]);
  const [published, setPublished] = useState(false);
  const archive = mode === 'archive';

  const run = useMutation({
    mutationFn: async (): Promise<void> => {
      if (archive) {
        await archiveReportDataset(dataset.id, reason.trim());
      } else {
        await deleteReportDataset(dataset.id);
      }
    },
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.reportDatasets.all() });
      showDone(archive ? t('reportDatasets.lifecycle.archived') : t('reportDatasets.lifecycle.deleted'));
      onClose();
    },
    onError: (error) => {
      const blockers = dependantsOf(error);
      if (blockers.length > 0) {
        setDependants(blockers);
        return;
      }

      if (!archive && error instanceof EcrApiError && error.problem.errorCode === DatasetConflictCode) {
        setPublished(true);
        return;
      }

      showApiError(error);
    },
  });
  const loading = usePendingLoading(run.isPending);

  return (
    <Modal
      opened
      onClose={onClose}
      title={archive ? t('reportDatasets.lifecycle.archiveTitle') : t('reportDatasets.lifecycle.deleteTitle')}
      size="lg"
    >
      <Stack gap="sm">
        <Text size="sm">
          {archive
            ? t('reportDatasets.lifecycle.archiveLead', { view: `rpt.ds_${dataset.code}` })
            : t('reportDatasets.lifecycle.deleteLead', { code: dataset.code })}
        </Text>

        {archive && (
          <Textarea
            required
            data-autofocus
            autosize
            minRows={2}
            maxLength={500}
            label={t('reportDatasets.lifecycle.reason')}
            description={t('reportDatasets.lifecycle.reasonHint')}
            value={reason}
            onChange={(event) => setReason(event.currentTarget.value)}
          />
        )}

        {dependants.length > 0 && (
          <Alert color="statusError" title={t('reportDatasets.lifecycle.inUseTitle')} role="alert" data-dataset-dependants="">
            <Text size="sm">{t('reportDatasets.lifecycle.inUseHint')}</Text>
            <List size="sm" spacing={2} mt="xs">
              {dependants.map((name) => (
                <List.Item key={name}>{name}</List.Item>
              ))}
            </List>
          </Alert>
        )}

        {published && (
          <Alert color="statusError" role="alert">
            {t('reportDatasets.lifecycle.published')}
          </Alert>
        )}

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            {...(archive ? {} : { color: 'statusError' })}
            disabled={(archive && reason.trim().length === 0) || published}
            loading={loading}
            onClick={() => {
              if (run.isPending) {
                return;
              }

              setDependants([]);
              run.mutate();
            }}
          >
            {archive ? t('reportDatasets.lifecycle.archiveSubmit') : t('reportDatasets.lifecycle.deleteSubmit')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
