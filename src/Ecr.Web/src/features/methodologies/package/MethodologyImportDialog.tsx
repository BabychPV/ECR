import { useEffect, useRef, useState, type JSX } from 'react';
import { Alert, Anchor, Badge, Button, Checkbox, FileInput, Group, List, Modal, ScrollArea, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { planMethodologyImport, type MethodologyImportItem, type MethodologyImportReport } from './methodologyPackageApi';
import {
  actionText,
  isImportable,
  issueText,
  parsePackageText,
  refusalText,
  type MethodologyPackage,
} from './methodologyPackageModel';

type Phase = 'pick' | 'review' | 'confirm' | 'done';

/** A fresh report from a `409` refusal (the plan is stale) or `422` (a blocked item was chosen): the server puts it in the response extension. */
export function reportOfProblem(error: unknown): MethodologyImportReport | null {
  if (!(error instanceof EcrApiError)) return null;

  const report = error.problem.extensions2?.['report'];

  return typeof report === 'object' && report !== null && 'planHash' in report ? (report as MethodologyImportReport) : null;
}

/** Whether this is the refusal "the import plan is stale" (`409`). */
export function isPlanStale(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 409;
}

function actionColor(action: string): string {
  switch (action) {
    case 'createMethodology':
    case 'addVersion':
      return 'statusSuccess';
    case 'unchanged':
      return 'gray';
    default:
      return 'statusDanger';
  }
}

function ItemRow({
  item,
  checked,
  busy,
  onToggle,
}: {
  readonly item: MethodologyImportItem;
  readonly checked: boolean;
  readonly busy: boolean;
  readonly onToggle: () => void;
}): JSX.Element {
  const name = localized({ values: item.name });
  const importable = isImportable(item);

  return (
    <Table.Tr data-mpkg-import-row={item.code} data-mpkg-action={item.action}>
      <Table.Td>
        <Checkbox
          aria-label={t('methodologyPackage.selectRow', { code: item.code })}
          checked={checked}
          disabled={!importable || busy}
          onChange={onToggle}
        />
      </Table.Td>
      <Table.Td>
        <Text size="sm" fw={500}>
          {item.code}
        </Text>
        {name !== '' && name !== item.code && (
          <Text size="xs" c="dimmed">
            {name}
          </Text>
        )}
      </Table.Td>
      <Table.Td>
        <Badge color={actionColor(item.action)} variant="light" tt="none">
          {actionText(item.action)}
        </Badge>
        {item.version !== null && item.version !== undefined && (
          <Text size="xs" mt="xs">
            {t('methodologyPackage.versionLabel', { version: item.version })}
            {item.requestedVersion !== null && item.requestedVersion !== undefined
              ? ` ${t('methodologyPackage.versionWas', { requested: item.requestedVersion })}`
              : ''}
          </Text>
        )}
        {item.tests > 0 && (
          <Text size="xs" c="dimmed">
            {t('methodologyPackage.testsCount', { count: item.tests })}
          </Text>
        )}
      </Table.Td>
      <Table.Td>
        {item.blockers.length === 0 && item.warnings.length === 0 ? (
          <Text size="xs" c="dimmed">
            {t('methodologyPackage.noRemarks')}
          </Text>
        ) : (
          <List size="xs" spacing={2}>
            {item.blockers.map((issue, index) => (
              <List.Item key={`b:${issue.code}:${String(index)}`} data-mpkg-blocker={issue.code}>
                <Text span size="xs" c="statusDanger" fw={600}>
                  {t('methodologyPackage.blockerMark')}
                </Text>{' '}
                {issueText(issue)}
              </List.Item>
            ))}
            {item.warnings.map((issue, index) => (
              <List.Item key={`w:${issue.code}:${String(index)}`} data-mpkg-warning={issue.code}>
                <Text span size="xs" c="statusWarning" fw={600}>
                  {t('methodologyPackage.warningMark')}
                </Text>{' '}
                {issueText(issue)}
              </List.Item>
            ))}
          </List>
        )}
      </Table.Td>
    </Table.Tr>
  );
}

/**
 * "Import methodologies" (`Calculation.EditFormula`): file → validation (nothing is written) → choosing methodologies →
 * confirmation → writing drafts.
 *
 * ⛔ Error protection: the file is checked before the request (size, JSON, format, version); nothing is pre-selected;
 * a blocked or already existing methodology cannot be marked; before writing there is a separate confirmation with a summary; the write
 * accepts only the plan hash of the last validation. The import only CREATES methodologies and draft versions — existing ones are not changed.
 *
 * ⚠ `409` (the database changed between validation and write) is not an error for the person: a fresh report is shown, the selection narrows
 * to what can still be imported, and we ask to confirm again.
 */
export function MethodologyImportDialog({ onClose }: { readonly onClose: () => void }): JSX.Element {
  useReturnFocusOnUnmount();
  const queryClient = useQueryClient();

  const [phase, setPhase] = useState<Phase>('pick');
  const [fileError, setFileError] = useState<string | null>(null);
  const [pkg, setPkg] = useState<MethodologyPackage | null>(null);
  const [report, setReport] = useState<MethodologyImportReport | null>(null);
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [staleNotice, setStaleNotice] = useState(false);
  const [done, setDone] = useState<MethodologyImportReport | null>(null);

  // Request counter: the response to a previous file is ignored (the person managed to choose another).
  const seq = useRef(0);
  // ⛔ Write lock: `apply.isPending` updates only with the next render, while the second click arrives earlier.
  const writing = useRef(false);
  const headingRef = useRef<HTMLHeadingElement>(null);

  const adopt = (fresh: MethodologyImportReport, keep: ReadonlySet<string>): void => {
    const importable = new Set(fresh.items.filter(isImportable).map((item) => item.code));
    setReport(fresh);
    setSelected(new Set([...keep].filter((code) => importable.has(code))));
  };

  const planRun = useMutation({
    meta: { handled: true },
    mutationFn: (args: { readonly package: MethodologyPackage; readonly seq: number }) =>
      planMethodologyImport({ package: args.package, select: null, planHash: null }, true).then((fresh) => ({
        fresh,
        seq: args.seq,
      })),
    onSuccess: (result) => {
      if (result.seq !== seq.current) return;
      adopt(result.fresh, new Set());
      setPhase('review');
    },
  });

  const apply = useMutation({
    meta: { handled: true },
    mutationFn: (args: { readonly package: MethodologyPackage; readonly select: string[]; readonly planHash: string }) =>
      planMethodologyImport({ package: args.package, select: args.select, planHash: args.planHash }, false),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.methodologies.all() });
      showDone(t('methodologyPackage.importDone', { count: result.totals.versionsToCreate }));
      setDone(result);
      setPhase('done');
    },
    onError: (error) => {
      // ⛔ 409/422: nothing was written. A fresh report, the selection — only what can still be imported, and a step back to the preview.
      const fresh = reportOfProblem(error);
      if (fresh !== null) {
        adopt(fresh, selected);
        setStaleNotice(isPlanStale(error));
      }
      setPhase('review');
    },
  });

  // Focus goes to the step heading: a screen reader announces where the person ended up (the dialog changes content in place).
  useEffect(() => {
    if (phase !== 'pick') headingRef.current?.focus();
  }, [phase]);

  const pickFile = async (file: File | null): Promise<void> => {
    seq.current += 1;
    setFileError(null);
    setPkg(null);
    setReport(null);
    setSelected(new Set());
    setStaleNotice(false);
    setPhase('pick');
    planRun.reset();
    apply.reset();
    if (file === null) return;

    const parsed = parsePackageText(await file.text(), file.size);
    if (!parsed.ok) {
      setFileError(refusalText(parsed.reason));
      return;
    }

    setPkg(parsed.package);
    planRun.mutate({ package: parsed.package, seq: seq.current });
  };

  const busy = planRun.isPending || apply.isPending;
  const applyLoading = usePendingLoading(apply.isPending);
  const items = report?.items ?? [];
  const importable = items.filter(isImportable);
  const chosen = importable.filter((item) => selected.has(item.code));
  const newMethodologies = chosen.filter((item) => item.action === 'createMethodology').length;
  const withWarnings = chosen.filter((item) => item.warnings.length > 0).length;

  const toggle = (code: string): void => {
    const next = new Set(selected);
    if (next.has(code)) next.delete(code);
    else next.add(code);
    setSelected(next);
    setStaleNotice(false);
  };

  const toggleAll = (): void => {
    setSelected(chosen.length === importable.length ? new Set() : new Set(importable.map((item) => item.code)));
    setStaleNotice(false);
  };

  const doImport = (): void => {
    // ⛔ A double click must not write twice: while the request is running, the button does nothing.
    if (writing.current || apply.isPending || pkg === null || report === null || chosen.length === 0) return;
    writing.current = true;
    apply.mutate(
      { package: pkg, select: chosen.map((item) => item.code), planHash: report.planHash },
      { onSettled: () => (writing.current = false) },
    );
  };

  const statusLine = planRun.isPending
    ? t('methodologyPackage.checking')
    : report === null
      ? ''
      : t('methodologyPackage.planReady', {
          importable: importable.length,
          unchanged: report.totals.unchanged,
          blocked: report.totals.blocked,
        });

  const heading =
    phase === 'pick'
      ? t('methodologyPackage.stepPick')
      : phase === 'review'
        ? t('methodologyPackage.stepReview')
        : phase === 'confirm'
          ? t('methodologyPackage.stepConfirm')
          : t('methodologyPackage.stepDone');

  return (
    <Modal
      opened
      onClose={onClose}
      title={t('methodologyPackage.importTitle')}
      size="xl"
      closeOnClickOutside={!apply.isPending}
      closeOnEscape={!apply.isPending}
      data-mpkg-import-dialog=""
    >
      <Stack gap="md">
        <Text component="h2" size="md" fw={600} tabIndex={-1} ref={headingRef} style={{ outline: 'none' }} data-mpkg-step={phase}>
          {heading}
        </Text>

        <div role="status" aria-live="polite" data-mpkg-status="">
          {(phase === 'pick' || phase === 'review') && (
            <Text size="xs" c="dimmed">
              {statusLine}
            </Text>
          )}
        </div>

        {(phase === 'pick' || phase === 'review') && (
          <FileInput
            label={t('methodologyPackage.fileLabel')}
            description={t('methodologyPackage.fileHint')}
            placeholder={t('methodologyPackage.filePlaceholder')}
            accept=".json,application/json"
            clearable
            clearButtonProps={{ 'aria-label': t('methodologyPackage.fileClear') }}
            onChange={(file) => void pickFile(file)}
            error={fileError}
            disabled={apply.isPending}
            data-autofocus
            data-mpkg-file=""
          />
        )}

        {planRun.error !== null && <ErrorAlert error={planRun.error} />}

        {phase === 'review' && report !== null && (
          <>
            <Alert color="brand" variant="light" data-mpkg-safe="">
              {t('methodologyPackage.safeNote')}
            </Alert>

            {staleNotice && (
              <Alert color="statusWarning" variant="light" title={t('methodologyPackage.staleTitle')} role="alert" data-mpkg-stale="">
                {t('methodologyPackage.staleText')}
              </Alert>
            )}

            {apply.error !== null && !isPlanStale(apply.error) && <ErrorAlert error={apply.error} />}

            <ScrollArea.Autosize mah={380} type="auto">
              <Table striped withRowBorders data-mpkg-import-table="">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th w={40}>
                      <Checkbox
                        aria-label={t('methodologyPackage.selectAllImportable')}
                        checked={importable.length > 0 && chosen.length === importable.length}
                        indeterminate={chosen.length > 0 && chosen.length < importable.length}
                        disabled={importable.length === 0 || busy}
                        onChange={toggleAll}
                        data-mpkg-import-all=""
                      />
                    </Table.Th>
                    <Table.Th>{t('methodologyPackage.colMethodology')}</Table.Th>
                    <Table.Th>{t('methodologyPackage.colAction')}</Table.Th>
                    <Table.Th>{t('methodologyPackage.colRemarks')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {items.map((item) => (
                    <ItemRow key={item.code} item={item} checked={selected.has(item.code)} busy={busy} onToggle={() => toggle(item.code)} />
                  ))}
                </Table.Tbody>
              </Table>
            </ScrollArea.Autosize>

            {importable.length === 0 && (
              <Alert color="brand" variant="light" data-mpkg-nothing="">
                {report.totals.blocked > 0 ? t('methodologyPackage.nothingBlocked') : t('methodologyPackage.nothingUnchanged')}
              </Alert>
            )}

            <Group justify="space-between">
              <Text size="sm" role="status" aria-live="polite" data-mpkg-import-count="">
                {t('methodologyPackage.selectedCount', { count: chosen.length })}
              </Text>
              <Group gap="xs">
                <Button variant="default" onClick={onClose} disabled={apply.isPending}>
                  {t('common.cancel')}
                </Button>
                <Button disabled={chosen.length === 0 || busy} onClick={() => setPhase('confirm')} data-mpkg-import-next="">
                  {t('methodologyPackage.importNext')}
                </Button>
              </Group>
            </Group>
          </>
        )}

        {phase === 'confirm' && report !== null && (
          <Stack gap="sm" data-mpkg-confirm="">
            <Alert color="statusWarning" variant="light" title={t('methodologyPackage.confirmTitle')}>
              <Stack gap="xs">
                <Text size="sm">
                  {t('methodologyPackage.confirmText', {
                    versions: chosen.length,
                    methodologies: newMethodologies,
                    existing: chosen.length - newMethodologies,
                  })}
                </Text>
                {withWarnings > 0 && <Text size="sm">{t('methodologyPackage.confirmWarnings', { count: withWarnings })}</Text>}
                <Text size="sm">{t('methodologyPackage.safeNote')}</Text>
              </Stack>
            </Alert>

            <List size="sm" data-mpkg-confirm-list="">
              {chosen.map((item) => (
                <List.Item key={item.code}>
                  {item.code} — {actionText(item.action)}, {t('methodologyPackage.versionLabel', { version: item.version ?? '' })}
                </List.Item>
              ))}
            </List>

            <Group justify="flex-end">
              <Button variant="default" onClick={() => setPhase('review')} disabled={apply.isPending} data-mpkg-confirm-back="">
                {t('methodologyPackage.back')}
              </Button>
              <Button loading={applyLoading} onClick={doImport} data-mpkg-confirm-run="">
                {t('methodologyPackage.confirmRun', { count: chosen.length })}
              </Button>
            </Group>
          </Stack>
        )}

        {phase === 'done' && done !== null && (
          <Stack gap="sm" data-mpkg-done={done.outcome}>
            <Alert
              color={done.applied ? 'statusSuccess' : 'brand'}
              variant="light"
              title={done.applied ? t('methodologyPackage.doneTitle') : t('methodologyPackage.doneNothingTitle')}
            >
              <Stack gap="xs">
                <Text size="sm">{done.applied ? t('methodologyPackage.doneText') : t('methodologyPackage.nothingUnchanged')}</Text>
                <List size="sm">
                  {done.items
                    .filter((item) => item.selected && item.versionId !== null && item.versionId !== undefined)
                    .map((item) => (
                      <List.Item key={item.code}>
                        <Anchor
                          component={Link}
                          to={`/admin/methodologies/${String(item.methodologyId)}/versions/${String(item.versionId)}/script`}
                          onClick={onClose}
                          data-mpkg-open-draft={item.code}
                        >
                          {t('methodologyPackage.openDraft', { code: item.code, version: item.version ?? '' })}
                        </Anchor>
                      </List.Item>
                    ))}
                </List>
              </Stack>
            </Alert>

            <Group justify="flex-end">
              <Button onClick={onClose} data-mpkg-close="">
                {t('common.close')}
              </Button>
            </Group>
          </Stack>
        )}
      </Stack>
    </Modal>
  );
}
