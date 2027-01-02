import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Group, List, Modal, Stack, Text, Textarea, Title } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { DatasetConflictCode, DatasetInvalidCode, publishDatasetDraft, validateDatasetDraft, type DatasetDiagnostic, type ReportDatasetPublished } from './api';
import { diagnosticPlace, diagnosticText } from './diagnosticText';
import { contractDiff, sameSpec, type ContractDiff, type DatasetSpec } from './draftModel';

/** Whether the draft changes what the report author sees (the composition, types or order of columns). */
export function contractChanged(diff: ContractDiff): boolean {
  return diff.added.length > 0 || diff.removed.length > 0 || diff.retyped.length > 0 || diff.reordered;
}

function diagnosticsOf(error: unknown): DatasetDiagnostic[] {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== DatasetInvalidCode) {
    return [];
  }

  const list = error.problem.extensions2?.['diagnostics'];
  return Array.isArray(list) ? (list as DatasetDiagnostic[]) : [];
}

/**
 * Publishing a draft (PLAN.md 7.6): what will change in the view for the report author — added, removed and retyped columns,
 * the order, the number of sources — and a mandatory reason. Publication regenerates the view `rpt.ds_<Code>` at once.
 *
 * ⛔ The dialog shows a check refusal (422) as remarks in place, not as a general message: a person must see which
 * cell to fix. 409 — someone else changed the draft: publishing is not possible, only close and re-read.
 */
export function PublishDatasetDialog({
  datasetId,
  viewName,
  draft,
  published,
  rowVersion,
  opened,
  onClose,
  onPublished,
}: {
  readonly datasetId: number;
  readonly viewName: string;
  readonly draft: DatasetSpec;
  /** The active revision; `null` — the first publication. */
  readonly published: DatasetSpec | null;
  readonly rowVersion: string;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onPublished: (result: ReportDatasetPublished) => void;
}): JSX.Element {
  const [reason, setReason] = useState('');
  const [rejected, setRejected] = useState<DatasetDiagnostic[]>([]);
  const [conflict, setConflict] = useState(false);
  const diff = contractDiff(published, draft);
  const nothingNew = published !== null && sameSpec(published, draft);

  const publish = useMutation({
    mutationFn: () => publishDatasetDraft(datasetId, rowVersion, reason.trim()),
    onSuccess: (result) => {
      onClose();
      onPublished(result);
    },
    onError: (error) => {
      if (error instanceof EcrApiError && error.problem.errorCode === DatasetConflictCode) {
        setConflict(true);
        return;
      }

      const diagnostics = diagnosticsOf(error);
      if (diagnostics.length > 0) {
        setRejected(diagnostics);
        return;
      }

      showApiError(error);
    },
  });
  const publishLoading = usePendingLoading(publish.isPending);

  // The dialog itself checks the saved draft on opening: the same rules as the «Check» button, and the same verdict
  // that publication would give — not the result of an older check, stale after edits.
  const validate = useMutation({ mutationFn: () => validateDatasetDraft(datasetId, draft), onError: showApiError });
  const { mutate: runValidate } = validate;
  useEffect(() => {
    runValidate();
  }, [runValidate]);
  const verdict = validate.data;
  const blocked = verdict !== undefined && !verdict.canPublish;
  const unverified = validate.isPending || validate.isError;

  return (
    <Modal opened={opened} onClose={onClose} title={t('reportDatasets.publish.title')} size="lg">
      <Stack gap="sm">
        <Text size="sm">{t('reportDatasets.publish.lead', { view: `rpt.${viewName}` })}</Text>

        <Stack gap="xs" data-dataset-contract-diff="">
          <Title order={3} size="h5">
            {t('reportDatasets.publish.diffTitle')}
          </Title>
          {published === null ? (
            <Text size="sm">{t('reportDatasets.publish.first', { columns: draft.columns.length, sources: draft.sources.length })}</Text>
          ) : nothingNew ? (
            <Text size="sm" data-publish-nothing="">
              {t('reportDatasets.publish.nothing')}
            </Text>
          ) : !contractChanged(diff) && diff.sourcesBefore === diff.sourcesAfter ? (
            <Text size="sm">{t('reportDatasets.publish.sameContract')}</Text>
          ) : (
            <List size="sm" spacing="xs">
              {diff.added.length > 0 && <List.Item>{t('reportDatasets.publish.added', { columns: diff.added.join(', ') })}</List.Item>}
              {diff.removed.length > 0 && (
                <List.Item>
                  <Text size="sm" c="statusError" span>
                    {t('reportDatasets.publish.removed', { columns: diff.removed.join(', ') })}
                  </Text>
                </List.Item>
              )}
              {diff.retyped.map((change) => (
                <List.Item key={change.code}>
                  {t('reportDatasets.publish.retyped', { column: change.code, from: change.from, to: change.to })}
                </List.Item>
              ))}
              {diff.reordered && <List.Item>{t('reportDatasets.publish.reordered')}</List.Item>}
              {diff.sourcesBefore !== diff.sourcesAfter && (
                <List.Item>{t('reportDatasets.publish.sources', { before: diff.sourcesBefore, after: diff.sourcesAfter })}</List.Item>
              )}
            </List>
          )}
          {diff.removed.length > 0 && <Alert color="statusWarning">{t('reportDatasets.publish.removedWarning')}</Alert>}
        </Stack>

        <Textarea
          required
          data-autofocus
          autosize
          minRows={2}
          maxLength={500}
          label={t('reportDatasets.publish.reason')}
          description={t('reportDatasets.publish.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
        />

        {validate.isPending && (
          <Text size="sm" c="dimmed" role="status" data-publish-checking="">
            {t('reportDatasets.publish.checking')}
          </Text>
        )}

        {verdict !== undefined && (verdict.diagnostics.length > 0 || blocked) && (
          <Alert
            color={blocked ? 'statusError' : 'statusWarning'}
            title={blocked ? t('reportDatasets.publish.blocked') : t('reportDatasets.publish.remarks')}
            data-publish-check=""
          >
            <List size="sm" spacing="xs">
              {verdict.diagnostics.map((diagnostic, index) => {
                const place = diagnosticPlace(diagnostic);
                return (
                  <List.Item key={index}>
                    {place.length > 0 && <strong>{`${place}: `}</strong>}
                    {diagnosticText(diagnostic)}
                  </List.Item>
                );
              })}
            </List>
          </Alert>
        )}

        {rejected.length > 0 && (
          <Alert color="statusError" title={t('reportDatasets.publish.rejected')} role="alert">
            <List size="sm" spacing="xs">
              {rejected.map((diagnostic, index) => {
                const place = diagnosticPlace(diagnostic);
                return (
                  <List.Item key={index}>
                    {place.length > 0 && <strong>{`${place}: `}</strong>}
                    {diagnosticText(diagnostic)}
                  </List.Item>
                );
              })}
            </List>
          </Alert>
        )}

        {conflict && (
          <Alert color="statusError" title={t('reportDatasets.editor.conflictTitle')} role="alert">
            {t('reportDatasets.publish.conflict')}
          </Alert>
        )}

        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={reason.trim().length === 0 || conflict || blocked || unverified || nothingNew}
            title={blocked ? t('reportDatasets.publish.blocked') : nothingNew ? t('reportDatasets.publish.nothing') : undefined}
            loading={publishLoading}
            onClick={() => {
              if (!opened || publish.isPending) {
                return;
              }

              setRejected([]);
              publish.mutate();
            }}
          >
            {t('reportDatasets.publish.submit')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
