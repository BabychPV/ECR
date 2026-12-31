import { useImperativeHandle, useRef, useState, type JSX, type Ref } from 'react';
import { Alert, Badge, Button, Group, Modal, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryEntryImportReport } from '@/api/types';
import { importRegistryEntries } from '@/features/registries/api';
import { ReadersQuestionAlert } from '@/features/registries/readers/ReadersQuestionAlert';
import { useSaveWithReaders } from '@/features/registries/readers/useSaveWithReaders';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';

/** Where to import. */
export interface RegistryImportPanelProps {
  /** Code of the registry whose entries are imported into. */
  registryCode: string;

  /** D-211: External registry — entries only by sync from AF, import unavailable. */
  disabled?: boolean;

  /**
   * Managed mode: no own button, file choice opens `handleRef.current.pick()` — for
   * an item in the page header (REG-UI 3/3). The preview report and "Apply" stay here.
   */
  hideButton?: boolean;
  handleRef?: Ref<RegistryImportHandle>;
}

/** What the panel exposes outward in managed mode. */
export interface RegistryImportHandle {
  /** Opens the file-choice dialog (does nothing if import is disabled). */
  pick: () => void;
}

/**
 * Registry entry import from CSV (`BE-24`).
 *
 * ⚠ The pattern is the same as in `features/import/ImportPanel.tsx` (file choice →
 * mandatory preview → apply), BUT this is NOT a preview/apply token.
 * The contract is ONE endpoint with a boolean `dryRun`: the first call (`dryRun=true`)
 * writes nothing and returns a report for review, the second (`dryRun=false`)
 * re-sends THE SAME file — which is why the chosen `File` stays in the
 * component state between the two calls, not the token of the first response.
 *
 * F404: a record that somebody else changed between the two calls is not written over. The
 * server leaves its row out, writes the others and names it in `conflicts`; the dialog then
 * stays open with the list.
 *
 * ⛔ All or nothing: if even one row has an error, the server writes nothing,
 * even with `dryRun=false`. The "Apply" button is unavailable while the preview
 * report has even one error (`blocked` below) — just as `ImportPanel`
 * blocks applying on conflicts or rejections.
 */
export function RegistryImportPanel({
  registryCode,
  disabled = false,
  hideButton = false,
  handleRef,
}: RegistryImportPanelProps): JSX.Element {
  const queryClient = useQueryClient();
  const picker = useRef<HTMLInputElement>(null);

  useImperativeHandle(
    handleRef,
    () => ({
      pick: () => {
        if (!disabled) picker.current?.click();
      },
    }),
    [disabled],
  );
  const [file, setFile] = useState<File | null>(null);
  const [report, setReport] = useState<RegistryEntryImportReport | null>(null);
  // Which checked file the dialog is about: an answer to a question about one file never applies another.
  const [checkNo, setCheckNo] = useState(0);

  // ⛔ L9-44: the registry the file was checked AGAINST. The panel lives on when
  // another registry is chosen on the page (`registryCode` changes without remounting),
  // and without this binding "Apply" sent a file checked against one
  // registry into the entries of another. A report of a foreign registry is not shown.
  const [target, setTarget] = useState<string | null>(null);
  const reviewed = report !== null && target === registryCode ? report : null;

  const preview = useMutation({
    mutationFn: ({ code, selected }: { code: string; selected: File }) =>
      importRegistryEntries(code, selected, true),
    onSuccess: (result, { code, selected }) => {
      // ⚠ The file is remembered TOGETHER with the report and the registry: "Apply"
      // will send exactly it and to the same place, and not ask to choose again.
      setTarget(code);
      setFile(selected);
      setReport(result);
      setCheckNo((current) => current + 1);
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const previewLoading = usePendingLoading(preview.isPending);

  const apply = useMutation({
    mutationFn: () => {
      if (file === null || target !== registryCode) {
        // Unreachable from the UI: the button below is only in the dialog of a checked file.
        return Promise.reject(new Error('registry import: apply without a file'));
      }

      // ⛔ THE SAME file, a second time: the contract does not carry a first-call token —
      // the intent is confirmed by re-reading the file with `dryRun=false`, not by
      // presenting a power of attorney.
      return importRegistryEntries(target, file, false, report?.baseVersions);
    },
    onSuccess: async (result) => {
      setReport(result);
      const code = target ?? registryCode;

      // ⚠ `applied` is not the same as "the request went through": a race between preview and
      // apply (someone else added an entry with the same code) leaves
      // `applied: false` even in a `200` response to the second call. The list
      // is re-read and the dialog closes only when something was really written.
      if (result.applied) {
        await queryClient.invalidateQueries({ queryKey: queryKeys.registries.entries(code) });
        setFile(null);
        // F404: rows that were left out stay on the screen until the person closes them.
        if ((result.conflicts ?? []).length === 0) setReport(null);
        showDone(
          t('registry.import.applied', {
            added: result.added,
            updated: result.updated,
            unchanged: result.unchanged,
          }),
        );
      }
    },
    onError: showApiError,
  });

  // ⛔ The main blocking condition: even one row error in the preview — the server
  // will write nothing even if "Apply" is pressed. The button below must
  // stay unavailable EXACTLY under this condition.
  const blocked = (reviewed?.errors.length ?? 0) > 0;

  // F404: records somebody else changed after the check. The answer to "Apply" names them; the same file with the
  // same versions would only be told the same again, so there is nothing to apply any more.
  const conflicts = reviewed?.conflicts ?? [];
  const finished = conflicts.length > 0;
  // With an error in the file nothing was written because of the error: `blockedHint` says so.
  const conflictsText = reviewed?.applied
    ? t('registry.import.conflictsHint')
    : blocked
      ? null
      : t('registry.import.conflictsNothing');

  // ⚠ The server report had no such field before Y5-07 — then we simply do not show the changes.
  const changes = reviewed?.changes ?? [];

  function close(): void {
    setReport(null);
    setFile(null);
  }

  return (
    <>
      {/* The hidden `input[type=file]` behind the button — the same technique as in
          `ImportPanel.tsx`: the native element gives the file-choice dialog and works
          from the keyboard, the button only clicks it. */}
      <input
        ref={picker}
        type="file"
        accept=".csv"
        hidden
        aria-hidden="true"
        tabIndex={-1}
        onChange={(event) => {
          const selected = event.currentTarget.files?.[0];
          if (selected !== undefined) preview.mutate({ code: registryCode, selected });

          // Allows choosing the same file a second time: without a reset a repeated
          // choice does not fire `change`.
          event.currentTarget.value = '';
        }}
      />

      {!hideButton && (
        <Button
          variant="default"
          disabled={disabled}
          loading={previewLoading}
          onClick={() => picker.current?.click()}
        >
          {t('registry.import.pick')}
        </Button>
      )}

      <Modal opened={reviewed !== null} onClose={close} title={t('registry.import.title')} size="lg">
        {reviewed !== null && (
          <Stack gap="sm">
            <Group gap="xs">
              <Badge variant="light">{t('registry.import.added', { count: reviewed.added })}</Badge>
              <Badge variant="light">{t('registry.import.updated', { count: reviewed.updated })}</Badge>
              <Badge variant="light">
                {t('registry.import.unchanged', { count: reviewed.unchanged })}
              </Badge>
              {reviewed.errors.length > 0 && (
                <Badge color="statusError">
                  {t('registry.import.errorsCount', { count: reviewed.errors.length })}
                </Badge>
              )}
            </Group>

            {blocked && (
              // ⛔ Applying is blocked ENTIRELY, not "apply the rest":
              // the server answers with the same "all or nothing", and imitating
              // partial apply here would show success where
              // the server will refuse.
              <Alert color="statusWarning" title={t('registry.import.blockedTitle')}>
                {t('registry.import.blockedHint')}
              </Alert>
            )}

            {finished && (
              <>
                <Alert color="statusWarning" title={t('registry.import.conflictsTitle', { count: conflicts.length })}>
                  {conflictsText}
                </Alert>
                <Table striped withTableBorder className="ecr-sticky-head">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('registry.import.row')}</Table.Th>
                      <Table.Th>{t('registry.import.entryKey')}</Table.Th>
                      <Table.Th>{t('registry.import.reason')}</Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {conflicts.map((conflict) => (
                      <Table.Tr key={conflict.row}>
                        <Table.Td>{conflict.row}</Table.Td>
                        <Table.Td>{conflict.key}</Table.Td>
                        <Table.Td>{t(conflict.messageKey, { ...conflict.params })}</Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </>
            )}

            {reviewed.errors.length > 0 && (
              <Table striped withTableBorder className="ecr-sticky-head">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('registry.import.row')}</Table.Th>
                    <Table.Th>{t('registry.import.entryKey')}</Table.Th>
                    <Table.Th>{t('registry.import.field')}</Table.Th>
                    <Table.Th>{t('registry.import.reason')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {reviewed.errors.map((error, index) => (
                    <Table.Tr
                      key={`${String(error.row)}:${error.key}:${error.field ?? ''}:${String(index)}`}
                    >
                      <Table.Td>{error.row}</Table.Td>
                      <Table.Td>{error.key}</Table.Td>
                      <Table.Td>{error.field ?? '—'}</Table.Td>

                      {/* ⛔ `messageKey` is a client CATALOG key, not ready
                          text (like server error codes): render
                          only via `t()`. A raw key on screen would look like
                          `err.registryImport.duplicateCode` instead of a sentence. */}
                      <Table.Td>{t(error.messageKey, { ...error.params })}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            )}

            {/* ⛔ Y5-07: what exactly will change in EXISTING entries — the old and new field value.
                Excel changes values itself when saving a CSV (leading zeros, exponent, dates
                in a regional format), and the "updated: N" counter did not show this. */}
            {changes.length > 0 && (
              <>
                <Text fw={600} size="sm">
                  {t('registry.import.changesTitle', { count: changes.length })}
                </Text>
                {reviewed.changesTruncated === true && (
                  <Text size="sm" c="dimmed">
                    {t('registry.import.changesTruncated', { count: changes.length })}
                  </Text>
                )}
                <Table striped withTableBorder className="ecr-sticky-head">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('registry.import.row')}</Table.Th>
                      <Table.Th>{t('registry.import.entryKey')}</Table.Th>
                      <Table.Th>{t('registry.import.field')}</Table.Th>
                      <Table.Th>{t('registry.import.oldValue')}</Table.Th>
                      <Table.Th>{t('registry.import.newValue')}</Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {changes.map((change, index) => (
                      <Table.Tr key={`${String(change.row)}:${change.key}:${change.field}:${String(index)}`}>
                        <Table.Td>{change.row}</Table.Td>
                        <Table.Td>{change.key}</Table.Td>
                        <Table.Td>{change.field}</Table.Td>
                        <Table.Td>{change.oldValue ?? '—'}</Table.Td>
                        <Table.Td>{change.newValue ?? '—'}</Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </>
            )}

            {finished ? (
              <Group justify="flex-end">
                <Button onClick={close}>{t('common.close')}</Button>
              </Group>
            ) : (
              <ApplyImport
                key={checkNo}
                registryCode={registryCode}
                changedFields={reviewed.changedFields ?? []}
                blocked={blocked}
                applying={apply.isPending}
                onApply={() => apply.mutate()}
                onCancel={close}
              />
            )}
          </Stack>
        )}
      </Modal>
    </>
  );
}

/**
 * The end of the dialog. F246: one question for the whole file - which formulas and scripts read the fields it changes in existing
 * records. Lives only while the dialog shows the file: an answer that comes after it is closed applies nothing.
 */
function ApplyImport({
  registryCode,
  changedFields,
  blocked,
  applying,
  onApply,
  onCancel,
}: {
  readonly registryCode: string;
  readonly changedFields: readonly string[];
  readonly blocked: boolean;
  readonly applying: boolean;
  readonly onApply: () => void;
  readonly onCancel: () => void;
}): JSX.Element {
  const checked = useSaveWithReaders(registryCode, changedFields, !blocked && !applying, onApply);
  const loading = usePendingLoading(applying || checked.asking);

  return (
    <>
      <ReadersQuestionAlert question={checked.question} />
      <Group justify="flex-end">
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={blocked} loading={loading} onClick={checked.request}>
          {t('registry.import.apply')}
        </Button>
      </Group>
    </>
  );
}
