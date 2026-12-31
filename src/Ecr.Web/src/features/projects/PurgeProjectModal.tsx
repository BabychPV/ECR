import { useEffect, useState, type JSX } from 'react';
import { Alert, Anchor, Button, Code, Group, List, Loader, Modal, Stack, Text, Textarea, TextInput } from '@mantine/core';
import { Link } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError } from '@/shared/ui/notify';
import { usePurgePreview, usePurgeProject } from './purgeProject';

/** Longest reason — the same limit as on the server (`PurgeProjectHandler.MaxReasonLength`). */
const MaxReasonLength = 500;

/**
 * The Sources page (source event maps) — a literal, like `AdminUnitsPath` in `features/mapping/UnitChangeAction.tsx`: the
 * features layer does not import `app/routes` (ClientLayerRulesTests).
 */
const AdminSourcesPath = '/admin/sources';

/** Position of the code in the label translation: a translation may place `{code}` anywhere in the sentence. */
const CodeMarker = '⁣';

/** Label as plain text in which only the project code itself is monospaced. */
function CodeLabel({ text, code }: { readonly text: string; readonly code: string }): JSX.Element {
  const [before, ...rest] = text.split(CodeMarker);
  if (rest.length === 0) return <>{text}</>;

  return (
    <>
      {before}
      <Code data-purge-code="">{code}</Code>
      {rest.join(code)}
    </>
  );
}

/**
 * ✎ 25.11: the "Delete project with all data" dialog (Lifecycle tab, only `Project.DeleteWithData`).
 *
 * ⛔ Irreversible: a list of what will disappear (documents with keys, counts of cells, results, issues, approvals,
 * months), a warning, the project code typed EXACTLY and a mandatory reason. An archive (B69) or dependent documents of other
 * projects (B80) — the reason is visible, the button unavailable (the server would refuse with 409 anyway).
 */
export function PurgeProjectModal({
  projectId,
  code,
  periodKind,
  opened,
  onClose,
  onDeleted,
}: {
  readonly projectId: number;
  readonly code: string;
  /** `PeriodKind` of the project; without it the periods are named as months. */
  readonly periodKind?: string | undefined;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onDeleted: () => void;
}): JSX.Element {
  const preview = usePurgePreview(projectId, opened);
  const purge = usePurgeProject(projectId, onDeleted);
  // FR-14.26: the spinner only when deletion takes longer than the threshold, not from the first frame.
  const purgingBusy = usePendingLoading(purge.isPending);
  const [typed, setTyped] = useState('');
  const [reason, setReason] = useState('');

  useEffect(() => {
    if (opened) {
      setTyped('');
      setReason('');
    }
  }, [opened]);

  useEffect(() => {
    if (purge.error !== null) showApiError(purge.error);
  }, [purge.error]);

  const data = preview.data;
  const incomplete = data?.incomplete ?? null;
  const blocked = data === undefined || data.blocker !== null;
  // ✎ project-window (§7.8, decision 14.12): calculation stream data for the project's months — shown only when there is something to delete.
  const streamData = data?.calcSubjectStreamData ?? null;
  const streamCodes = data?.calcSubjectStreams ?? [];
  const streamTotal =
    streamData === null
      ? 0
      : streamData.sourceRows + streamData.runs + streamData.results + streamData.issues + streamData.periods + streamData.sourceProjectYears;
  const ready = !blocked && typed === code && reason.trim().length > 0;

  return (
    <Modal opened={opened} onClose={onClose} title={t('projects.purge.title', { code })} size="lg">
      <Stack gap="sm" data-purge-dialog="">
        <Alert color="statusError" variant="light" data-purge-irreversible="">
          {t('projects.purge.irreversible')}
        </Alert>

        {preview.isPending && (
          <Group gap="xs">
            <Loader size="xs" />
            <Text size="sm">{t('projects.purge.loading')}</Text>
          </Group>
        )}
        {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}

        {data !== undefined && (
          <>
            {data.archivedPeriodKeys.length > 0 || data.blocker === 'err.ECR-PRD-0409.purgeArchived' ? (
              <Alert color="statusWarning" data-purge-blocker="archived">
                {t('projects.purge.archived', {
                  periods: data.archivedPeriodKeys.map((k) => periodNameOf(k, periodKind)).join(', ') || '—',
                })}
              </Alert>
            ) : null}

            {/* ✎ b29 AC-5: the previous deletion was interrupted — how much is already deleted; a retry continues. */}
            {incomplete !== null && (
              <Alert color="statusError" data-purge-incomplete="">
                {t('projects.purge.incomplete', { deleted: incomplete.deleted, total: incomplete.total })}
              </Alert>
            )}

            {/* ✎ R3 C2-b: event maps on the project's OWN documents — their own reason and way out (Sources), not "read by other projects". */}
            {data.eventMaps.length > 0 && (
              <Alert color="statusWarning" data-purge-blocker="eventMaps">
                <Text size="sm" fw={500}>
                  {t('projects.purge.eventMaps')}
                </Text>
                <List size="sm">
                  {data.eventMaps.map((d) => (
                    <List.Item key={d.documentId}>{d.businessKey}</List.Item>
                  ))}
                </List>
                <Anchor component={Link} to={AdminSourcesPath} size="sm" data-purge-sources-link="">
                  {t('projects.purge.eventMapsLink')}
                </Anchor>
              </Alert>
            )}

            {/* ✎ R3 C2-g: the warning does not block — the decision is the person's. */}
            {data.warnings.map((warning) => (
              <Alert key={warning} color="statusWarning" variant="light" data-purge-warning={warning}>
                {warning === 'keptForTools' ? t('projects.purge.warning.keptForTools') : warning}
              </Alert>
            ))}

            {/* ✎ b27 (AC-2): dependents the caller cannot see are neither named nor counted — only the reason "hidden". */}
            {data.blocker === 'err.ECR-PRD-0409.purgeHasDependantsHidden' && (
              <Alert color="statusWarning" data-purge-blocker="dependantsHidden">
                {t('projects.purge.dependantsHidden')}
              </Alert>
            )}

            {data.dependants.length > 0 && (
              <Alert color="statusWarning" data-purge-blocker="dependants">
                <Text size="sm" fw={500}>
                  {t('projects.purge.dependants')}
                </Text>
                <List size="sm">
                  {data.dependants.map((d) => (
                    <List.Item key={`${String(d.documentId)}-${d.reason}`}>
                      {t('projects.purge.dependant', { project: d.projectCode, key: d.businessKey, reason: d.reason })}
                    </List.Item>
                  ))}
                </List>
              </Alert>
            )}

            <Text size="sm" fw={600}>
              {t('projects.purge.documents', { count: data.documents.length })}
            </Text>
            {data.documents.length === 0 ? (
              <Text size="sm" c="dimmed">
                {t('projects.purge.noDocuments')}
              </Text>
            ) : (
              <List size="sm" data-purge-documents="">
                {data.documents.map((d) => (
                  <List.Item key={d.documentId}>
                    {t('projects.purge.documentCells', {
                      key: d.businessKey,
                      template: d.templateCode ?? '—',
                      cells: d.cells,
                    })}
                  </List.Item>
                ))}
              </List>
            )}
            <Text size="sm" data-purge-counts="">
              {t('projects.purge.counts', {
                cells: data.counts.cells,
                results: data.counts.calculationResults,
                runs: data.counts.calculationRuns,
                issues: data.counts.calculationIssues,
                events: data.counts.approvalEvents,
                states: data.counts.approvalStates,
                snapshots: data.counts.submissionSnapshots,
                periods: data.counts.periods,
              })}
            </Text>
            {data.dataMonths.length > 0 && (
              <Text size="sm" c="dimmed">
                {t('projects.purge.months', { months: data.dataMonths.map((k) => periodNameOf(k, periodKind)).join(', ') })}
              </Text>
            )}
            {/* ✎ R3 C2-f: approved months are deleted without recovery — the person sees this before confirming. */}
            {data.approvedMonths.length > 0 && (
              <Text size="sm" fw={500} data-purge-approved-months="">
                {t('projects.purge.approvedMonths', { months: data.approvedMonths.map((k) => periodNameOf(k, periodKind)).join(', ') })}
              </Text>
            )}
            {/* ✎ project-window (§7.8; decision 14.12): calculation stream data for the months of this project is deleted together with
                it; approved stream months do not block, but the number is visible before confirming. */}
            {streamData !== null && streamTotal > 0 && (
              <>
                <Text size="sm" fw={600} data-purge-streams="">
                  {t('projects.purge.streams', { streams: streamCodes.join(', ') || '—' })}
                </Text>
                <Text size="sm" data-purge-stream-data="">
                  {t('projects.purge.streamData', {
                    rows: streamData.sourceRows,
                    runs: streamData.runs,
                    results: streamData.results,
                    issues: streamData.issues,
                    periods: streamData.periods,
                    years: streamData.sourceProjectYears,
                  })}
                </Text>
                {streamData.approvedPeriods > 0 && (
                  <Text size="sm" fw={500} data-purge-stream-approved="">
                    {t('projects.purge.streamApproved', { count: streamData.approvedPeriods })}
                  </Text>
                )}
              </>
            )}
          </>
        )}

        <Textarea
          label={t('projects.purge.reason')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={MaxReasonLength}
          autosize
          minRows={2}
          required
          disabled={blocked}
        />
        <TextInput
          label={<CodeLabel text={t('projects.purge.typeCode', { code: CodeMarker })} code={code} />}
          value={typed}
          onChange={(event) => setTyped(event.currentTarget.value)}
          autoComplete="off"
          spellCheck={false}
          // ⚠ Monospace is only for the code input field itself; `ff` on TextInput also hit the label (the whole label monospaced).
          styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
          disabled={blocked}
          data-autofocus
        />
      </Stack>
      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          color="statusError"
          disabled={!ready}
          loading={purgingBusy}
          onClick={() => purge.mutate({ code: typed, reason: reason.trim() })}
        >
          {incomplete === null ? t('projects.purge.confirm') : t('projects.purge.continue')}
        </Button>
      </Group>
    </Modal>
  );
}
