import { useEffect, useState, type JSX } from 'react';
import { Alert, Anchor, Button, Code, Group, List, Loader, Modal, Stack, Text, Textarea, TextInput } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { useDocumentPurgePreview, usePurgeDocument } from './purgeDocument';

/** Найдовша причина — та сама межа, що на сервері (`PurgeDocumentHandler.MaxReasonLength`). */
const MaxReasonLength = 500;

/** Сторінка Sources (мапи подій джерела) — літерал: шар features не імпортує `app/routes` (ClientLayerRulesTests). */
const AdminSourcesPath = '/admin/sources';

/** Місце ключа в перекладі підпису: переклад може ставити `{code}` будь-де в реченні. */
const CodeMarker = '⁣';

/** Підпис звичайним текстом, у якому моноширинний лише сам ключ документа. */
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

export interface PurgeDocumentModalProps {
  readonly documentId: number;
  /** Ключ документа (людина набирає його для підтвердження). */
  readonly code: string;
  readonly opened: boolean;
  readonly onClose: () => void;
}

/**
 * ✎ 29.11 (document-purge): діалог «Видалити документ з усіма даними» (меню «More», лише `Project.DeleteWithData`).
 * Окремий чанк: у маршруті сторінки документа лишається лише пункт меню (D-132).
 *
 * ⛔ Незворотне: перелік того, що зникне (кількості комірок, результатів, прогонів, проблем, погоджень, чату, місяці),
 * ТОЧНО набраний ключ документа й обов'язкова причина. Архів (B69), мапа подій джерела чи документи, що читають цей
 * (B80), — причина видима, кнопка недоступна (сервер однаково відмовить 409).
 */
export default function PurgeDocumentModal({ documentId, code, opened, onClose }: PurgeDocumentModalProps): JSX.Element {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const preview = useDocumentPurgePreview(documentId, opened);
  const purge = usePurgeDocument(documentId, async () => {
    onClose();
    // ⚠ Спершу перелік, потім перехід; кеш документа — після переходу (як `DeleteDocumentHost`).
    await queryClient.invalidateQueries({ queryKey: ['documents'] });
    showDone(t('documents.purged', { code }));
    await navigate('/');
    queryClient.removeQueries({ queryKey: ['document', documentId] });
    queryClient.removeQueries({ queryKey: ['document-tables', documentId] });
  });
  // ФВ-14.26: спінер — лише коли видалення триває довше за поріг, а не з першого кадру.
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
  const blocked = data === undefined || data.blocker !== null;
  const ready = !blocked && typed === code && reason.trim().length > 0;

  return (
    <Modal opened={opened} onClose={onClose} title={t('documents.purge.title', { code })} size="lg">
      <Stack gap="sm" data-purge-document-dialog="">
        <Alert color="statusError" variant="light" data-purge-irreversible="">
          {t('documents.purge.irreversible', { project: data?.projectCode ?? '—' })}
        </Alert>

        {preview.isPending && (
          <Group gap="xs">
            <Loader size="xs" />
            <Text size="sm">{t('documents.purge.loading')}</Text>
          </Group>
        )}
        {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}

        {data !== undefined && (
          <>
            {data.archivedPeriodKeys.length > 0 || data.blocker === 'err.ECR-DOC-0409.purgeArchived' ? (
              <Alert color="statusWarning" data-purge-blocker="archived">
                {t('documents.purge.archived', {
                  periods: data.archivedPeriodKeys.map((k) => formatPeriodKey(k)).join(', ') || '—',
                })}
              </Alert>
            ) : null}

            {data.eventMaps.length > 0 && (
              <Alert color="statusWarning" data-purge-blocker="eventMaps">
                <Text size="sm">{t('documents.purge.eventMaps')}</Text>
                <Anchor component={Link} to={AdminSourcesPath} size="sm" data-purge-sources-link="">
                  {t('projects.purge.eventMapsLink')}
                </Anchor>
              </Alert>
            )}

            {/* ✎ b27 (AC-2): залежних, яких викликач не бачить, не названо й не пораховано — лише причина «приховані». */}
            {data.blocker === 'err.ECR-DOC-0409.purgeHasDependantsHidden' && (
              <Alert color="statusWarning" data-purge-blocker="dependantsHidden">
                {t('documents.purge.dependantsHidden')}
              </Alert>
            )}

            {data.dependants.length > 0 && (
              <Alert color="statusWarning" data-purge-blocker="dependants">
                <Text size="sm" fw={500}>
                  {t('documents.purge.dependants')}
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

            <Text size="sm" data-purge-counts="">
              {t('documents.purge.counts', {
                cells: data.counts.cells,
                results: data.counts.calculationResults,
                runs: data.counts.calculationRuns,
                issues: data.counts.calculationIssues,
                events: data.counts.approvalEvents,
                states: data.counts.approvalStates,
                snapshots: data.counts.submissionSnapshots,
                messages: data.counts.chatMessages,
              })}
            </Text>
            {data.dataMonths.length > 0 && (
              <Text size="sm" c="dimmed">
                {t('documents.purge.months', { months: data.dataMonths.map((k) => formatPeriodKey(k)).join(', ') })}
              </Text>
            )}
            {data.approvedMonths.length > 0 && (
              <Text size="sm" fw={500} data-purge-approved-months="">
                {t('documents.purge.approvedMonths', {
                  months: data.approvedMonths.map((k) => formatPeriodKey(k)).join(', '),
                })}
              </Text>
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
          label={<CodeLabel text={t('documents.purge.typeCode', { code: CodeMarker })} code={code} />}
          value={typed}
          onChange={(event) => setTyped(event.currentTarget.value)}
          autoComplete="off"
          spellCheck={false}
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
          data-purge-document-confirm=""
          onClick={() => purge.mutate({ code: typed, reason: reason.trim() })}
        >
          {t('projects.purge.confirm')}
        </Button>
      </Group>
    </Modal>
  );
}
