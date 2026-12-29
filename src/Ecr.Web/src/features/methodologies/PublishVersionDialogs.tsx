import { Suspense, type JSX } from 'react';
import { Alert, Anchor, Button, Code, Skeleton, Stack, Table, Text, Textarea } from '@mantine/core';
import type { MethodologyPublicationDiff } from '@/api/types';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { lazyPart } from '@/shared/ui/lazyPart';

/** A1-02: the date field — behind `import()` (`D-132`), the same technique as `DocumentHeaderPanel`. */
const DateOnlyInput = lazyPart(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}));

/**
 * Version publication dialogs (reason and date) and the results diff — a separate lazy chunk (`D-132`): the methodology script
 * page stood at the 250 KB limit, while the dialogs are needed only after pressing "Publish".
 */
export function PublishVersionDialogs({
  methodologyId,
  publishing,
  publishReason,
  publishEffectiveFrom,
  publishDiff,
  publishLoading,
  isPending,
  onReason,
  onEffectiveFrom,
  onClosePublishing,
  onCloseDiff,
  onPublish,
}: {
  readonly methodologyId: number;
  readonly publishing: { readonly versionId: number } | null;
  readonly publishReason: string;
  readonly publishEffectiveFrom: string;
  readonly publishDiff: MethodologyPublicationDiff | null;
  readonly publishLoading: boolean;
  readonly isPending: boolean;
  readonly onReason: (value: string) => void;
  readonly onEffectiveFrom: (value: string) => void;
  readonly onClosePublishing: () => void;
  readonly onCloseDiff: () => void;
  readonly onPublish: () => void;
}): JSX.Element {
  return (
    <>
      <ResizableModal
        sizeKey="methodology.publish"
        opened={publishing !== null}
        onClose={onClosePublishing}
        title={t('methodologies.publishTitle')}
      >
        <Stack gap="sm">
          <Textarea
            label={t('methodologies.reason')}
            description={t('methodologies.reasonHint')}
            value={publishReason}
            onChange={(event) => onReason(event.currentTarget.value)}
            minRows={3}
            autosize
            data-autofocus
          />

          <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" />}>
            <DateOnlyInput
              label={t('methodologies.effectiveFrom')}
              description={t('methodologies.effectiveFromHint')}
              value={publishEffectiveFrom}
              onChange={onEffectiveFrom}
            />
          </Suspense>

          <Button
            disabled={publishReason.trim().length === 0 || publishEffectiveFrom.length === 0}
            loading={publishLoading}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the dialog is always mounted, "Cancel" does not reset the reason and date — the button of a closed `Modal`
              // (~200 ms in the DOM) published the version after the refusal.
              if (publishing === null || isPending) return;
              onPublish();
            }}
          >
            {t('methodologies.publish')}
          </Button>
        </Stack>
      </ResizableModal>

      <ResizableModal
        sizeKey="methodology.publishDiff"
        opened={publishDiff !== null}
        onClose={onCloseDiff}
        title={t('methodologies.diffTitle')}
        size="lg"
      >
        {publishDiff !== null && (
          <Stack gap="sm">
            <Text size="sm">
              {t('methodologies.diffNumeric')}: {publishDiff.numeric.before} → {publishDiff.numeric.after}
            </Text>
            <Text size="sm">
              {t('methodologies.diffCalendar')}: {publishDiff.calendar.before} → {publishDiff.calendar.after}
            </Text>

            <Text fw={600}>{t('methodologies.diffChanges')}</Text>
            {publishDiff.changes.length === 0 ? (
              <Text size="sm" c="dimmed">
                {t('methodologies.diffNone')}
              </Text>
            ) : (
              <Table striped withTableBorder>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('methodologies.testCode')}</Table.Th>
                    <Table.Th>{t('methodologies.output')}</Table.Th>
                    <Table.Th>{t('methodologies.before')}</Table.Th>
                    <Table.Th>{t('methodologies.after')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {publishDiff.changes.map((change) => (
                    <Table.Tr
                      key={`${change.testCode}:${change.outputCode}:${String(change.substanceEntryId)}`}
                    >
                      <Table.Td>{change.testCode}</Table.Td>
                      <Table.Td>{change.outputCode}</Table.Td>
                      <Table.Td>{change.before ?? '—'}</Table.Td>
                      <Table.Td>{change.after}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            )}

            <PublishRecalculation outcome={publishDiff.recalculation ?? null} />

            {(publishDiff.warnings ?? []).length > 0 && (
              <>
                <Text fw={600}>{t('methodologies.warnings')}</Text>
                <Code block>{(publishDiff.warnings ?? []).join('\n')}</Code>
              </>
            )}

            <SwitchedOffBindings methodologyId={methodologyId} bindings={publishDiff.switchedOffBindings ?? []} />
          </Stack>
        )}
      </ResizableModal>
    </>
  );
}

/**
 * fx-binding-change-marks-months: bindings the publication added switched off, with links to the months that are the reason and to the
 * list where a binding is switched on. The links open a new tab: the result of the publication is shown only once.
 */
function SwitchedOffBindings({
  methodologyId,
  bindings,
}: {
  readonly methodologyId: number;
  readonly bindings: NonNullable<MethodologyPublicationDiff['switchedOffBindings']>;
}): JSX.Element | null {
  if (bindings.length === 0) return null;
  return (
    <Alert color="statusWarning" data-testid="publish-switched-off">
      <Stack gap="xs">
        {bindings.map((binding) => {
          const values = {
            output: binding.outputCode,
            column: `${binding.tableCode}.${binding.columnCode}`,
            count: binding.monthCount,
          };
          const more = binding.monthCount - binding.months.length;
          return (
            <Stack gap="xs" key={`${binding.tableCode}|${binding.columnCode}|${binding.outputCode}`}>
              <Text size="sm">
                {t('methodologies.switchedOffApproved', values)}
              </Text>
              {binding.months.map((month) => (
                <Anchor
                  key={`${String(month.documentId)}|${String(month.periodKey)}`}
                  size="sm"
                  href={`/documents/${String(month.documentId)}?periodKey=${String(month.periodKey)}`}
                  target="_blank"
                  rel="noreferrer"
                >
                  {t('methodologies.switchedOffMonth', { document: month.documentId, period: formatPeriodKey(month.periodKey, month.periodKind ?? undefined) })}
                </Anchor>
              ))}
              {more > 0 && (
                <Text size="sm" c="dimmed">
                  {t('methodologies.switchedOffMore', { count: more })}
                </Text>
              )}
            </Stack>
          );
        })}
        <Anchor size="sm" href={`/admin/methodologies/${String(methodologyId)}/versions`} target="_blank" rel="noreferrer">
          {t('methodologies.switchedOffOpenBindings')}
        </Anchor>
      </Stack>
    </Alert>
  );
}

/**
 * fx-publish-failed-run-counts AC-2: what the publish queued for recalculation (calculated periods of the version's range)
 * and what it could not queue — a failure is shown here, not only written to the server log.
 */
function PublishRecalculation({
  outcome,
}: {
  readonly outcome: MethodologyPublicationDiff['recalculation'] | null;
}): JSX.Element | null {
  if (outcome === null || outcome === undefined) return null;
  // «None» only when nothing was queued AND nothing failed: with every enqueue failed it would read as reassurance.
  const queued =
    outcome.queuedPeriods > 0
      ? t('methodologies.recalcQueued', { periods: outcome.queuedPeriods, jobs: outcome.queuedJobs })
      : outcome.failedPeriods === 0
        ? t('methodologies.recalcNone')
        : null;
  return (
    <Stack gap="xs" data-testid="publish-recalculation">
      {!outcome.failed && queued !== null && <Text size="sm">{queued}</Text>}
      {outcome.failed && (
        <Text size="sm" c="statusError" role="alert">
          {t('methodologies.recalcFailed')}
        </Text>
      )}
      {!outcome.failed && outcome.failedPeriods > 0 && (
        <Text size="sm" c="statusError" role="alert">
          {t('methodologies.recalcFailedPeriods', { periods: outcome.failedPeriods })}
        </Text>
      )}
    </Stack>
  );
}
