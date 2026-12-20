import { useRef, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Modal, Stack, Table, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import {
  FallbackExportFileName,
  fetchUiStringExport,
  importUiStrings,
  isApplicable,
  rowErrorText,
  translationLanguages,
  type UiStringImportReport,
} from '@/features/localization/api';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { saveBlob } from '@/shared/download/saveBlob';
import { usePendingLoading } from '@/features/common/usePendingLoading';

/**
 * Exchange of interface translation via CSV (`BE-13` part 2).
 *
 * ⛔ The review before writing is not a wizard step that can be skipped but the very
 * mechanism of protection, and the reason is the same as in the sheet import
 * (`features/import/ImportPanel.tsx`): a file applied blindly silently
 * overwrites someone else's work. So the first call is ALWAYS `dryRun=true`, and
 * `dryRun=false` is sent only by the button that appears after the report.
 *
 * ⛔ Row errors are shown as CATALOGUE TEXT, not as `messageKey`. A raw
 * `err.ECR-REQ-0422.uiStringDuplicateKey` in the table is the same `D-138` that
 * once showed `login.title` instead of the system name: it looks technical and
 * therefore «as designed», while in fact the person does not know what to do with the file.
 *
 * ⛔ Without the `System.ManageLocalization` right there is no panel at all. The route
 * `/admin/ui-strings` itself is already under this right (`app/routes.ts`), and the check here
 * looks redundant — but it is not about the route, it is about the server answering
 * `403` to both actions. A component's promise must hold wherever it is mounted,
 * not only where it was first mounted.
 */

/*
 * ⛔ The five new labels of this screen go through `t()`, although the rows for them are NOT yet in
 * `09-seed.sql`: the seed is added by the integrator in a separate commit right after
 * this one. So until that commit two guards turn red, and this is an expected state
 * of the process, not a defect:
 *   • `EndpointCoverageTests.Кожен_рядок_якого_просить_клієнт_є_в_каталозі`
 *     will name exactly these five keys;
 *   • `a11y` («Technical keys on screen») will see `⟦uiStrings.exportCsv⟧`
 *     and the rest.
 *
 * ⛔ An English literal here would be WORSE than a red gate, and that is why there is
 * none. A literal turns nothing red — it silently takes the translation screen out from under both guards
 * and leaves a label that CANNOT be translated: exactly the debt that already lies in `shared/ui/notify.ts` and
 * `shared/ui/PageHeader.tsx` and that nobody removed. The existence of those places is
 * a debt,
 * not a permission.
 *
 * Keys the seed must add: `uiStrings.exportCsv`, `uiStrings.importCsv`,
 * `uiStrings.importCounts` (`{added}`, `{updated}`, `{unchanged}`),
 * `uiStrings.importBlockedHint`, `uiStrings.importReady`.
 */

export function UiStringsCsvPanel({
  language,
}: {
  /** Language of the page's «Translation» column — the single language of both actions; there is no separate CSV language choice. */
  readonly language: string;
}): JSX.Element | null {
  const session = useSession();
  const languages = useLanguages();
  const queryClient = useQueryClient();
  const picker = useRef<HTMLInputElement>(null);

  /*
   * ⚠ The language is ONE for both actions and is taken from the page: two separate fields
   * («export language» and «import language») would give a state in which Kazakh is exported
   * and Russian is uploaded. The reference language is never among the targets
   * (`translationLanguages`): the buttons exist for it, but are disabled with a hint.
   */
  const target = translationLanguages(languages.data).find((item) => item.code === language);
  const lang = target?.code ?? null;
  const languageName = target?.nameNative ?? language;

  /*
   * ⛔ The `File` itself is stored, not its content and not a «sign that a file was there»:
   * «Apply» must send THE SAME file that was just shown in the report.
   * Re-reading from the field would give a different file if it had been swapped in the meantime.
   */
  const [file, setFile] = useState<File | null>(null);
  const [report, setReport] = useState<UiStringImportReport | null>(null);
  const [exporting, setExporting] = useState(false);
  const [exportError, setExportError] = useState<unknown>(null);

  const preview = useMutation({
    mutationFn: (input: { lang: string; file: File }) =>
      importUiStrings({ lang: input.lang, file: input.file, dryRun: true }),
    onSuccess: setReport,
    onError: showApiError,
  });

  // ⚠ `ФВ-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const previewLoading = usePendingLoading(preview.isPending);

  const apply = useMutation({
    mutationFn: (input: { lang: string; file: File }) =>
      importUiStrings({ lang: input.lang, file: input.file, dryRun: false }),
    onSuccess: async (result) => {
      // The editor catalogue is re-read entirely: the import touches keys that are
      // not on screen, and a partial refresh would show half of the changes.
      await queryClient.invalidateQueries({ queryKey: ['ui-strings'] });

      setReport(null);
      setFile(null);
      showDone(t('uiStrings.saved', { revision: result.revision }));
    },
    onError: showApiError,
  });

  const applyLoading = usePendingLoading(apply.isPending);

  // ⛔ After all hooks, not before them: an early return above `useState` would change
  // the number of hooks between renders as soon as the `/me` response arrives.
  if (!can(session.data, 'System.ManageLocalization')) return null;

  const runExport = async (): Promise<void> => {
    if (exporting || lang === null) return;
    setExporting(true);
    setExportError(null);

    try {
      const downloaded = await fetchUiStringExport(lang);
      saveBlob(downloaded.blob, downloaded.fileName ?? FallbackExportFileName);
    } catch (failure) {
      setExportError(failure);
    } finally {
      setExporting(false);
    }
  };

  const close = (): void => {
    setReport(null);
    setFile(null);
  };

  return (
    <>
      <Stack gap="xs" mb="md">
        <Group gap="xs" align="end" justify="flex-end">
          <Button
            variant="default"
            loading={exporting}
            disabled={lang === null}
            onClick={() => void runExport()}
          >
            {t('uiStrings.exportCsvLang', { language: languageName })}
          </Button>

          {/* ⚠ A hidden `input[type=file]` behind the button: the native element
              cannot be styled, but it is what gives the file picker dialog and
              works from the keyboard (the same technique as in `ImportPanel`). */}
          <input
            ref={picker}
            type="file"
            accept=".csv,text/csv"
            hidden
            aria-hidden="true"
            tabIndex={-1}
            data-testid="ui-strings-csv-file"
            onChange={(event) => {
              const picked = event.currentTarget.files?.[0];

              if (picked !== undefined && lang !== null) {
                setFile(picked);

                // ⛔ ALWAYS a check, never a write: `dryRun` here is a literal in
                // the call, not a flag from state. State that can be set
                // the wrong way is exactly how «apply without review»
                // returns to the code unnoticed.
                preview.mutate({ lang, file: picked });
              }

              // The reset allows choosing THE SAME file a second time: without it
              // a repeated choice does not fire `change`, and the button «does not work».
              event.currentTarget.value = '';
            }}
          />

          <Button
            variant="default"
            loading={previewLoading}
            disabled={lang === null}
            onClick={() => picker.current?.click()}
          >
            {t('uiStrings.importCsvLang', { language: languageName })}
          </Button>
        </Group>

        {lang === null && (
          <Text size="xs" c="dimmed" ta="right" data-testid="ui-strings-csv-hint">
            {t('uiStrings.csvChooseLanguage')}
          </Text>
        )}

        {exportError !== null && <ErrorAlert error={exportError} />}
      </Stack>

      <Modal opened={report !== null} onClose={close} title={t('import.title')} size="xl">
        {report !== null && (
          <Stack gap="sm" data-testid="ui-strings-import-report">
            <Text size="sm" fw={500} data-testid="ui-strings-import-language">
              {t('uiStrings.importLanguage', { language: languageName })}
            </Text>
            <Group gap="xs">
              <Badge variant="light">
                {t('uiStrings.importCounts', {
                  added: report.added,
                  updated: report.updated,
                  unchanged: report.unchanged,
                })}
              </Badge>
              {report.errors.length > 0 && (
                <Badge color="statusError">
                  {t('import.rejected', { count: report.errors.length })}
                </Badge>
              )}
            </Group>

            {report.errors.length > 0 ? (
              <>
                {/* ⛔ The reason is named BEFORE the table: the person must first learn
                    that nothing was written, and only then read the list.
                    The reverse order reads as «part was accepted, here are the
                    rejected ones». */}
                <Alert color="statusWarning" title={t('import.blockedTitle')}>
                  {t('uiStrings.importBlockedHint')}
                </Alert>

                <Table striped withTableBorder className="ecr-sticky-head">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('import.row')}</Table.Th>
                      <Table.Th>{t('uiStrings.key')}</Table.Th>
                      <Table.Th>{t('import.reason')}</Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {report.errors.map((failure) => (
                      <Table.Tr key={`${String(failure.row)}:${failure.key}`}>
                        <Table.Td>{failure.row}</Table.Td>

                        {/* ⚠ `data-allow-dotted`: the catalogue key here is the report's DATA,
                            not an untranslated label (`D-138`). */}
                        <Table.Td data-allow-dotted>
                          <Text size="xs">{failure.key}</Text>
                        </Table.Td>
                        <Table.Td>{rowErrorText(failure.messageKey, failure.key, failure.params)}</Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </>
            ) : (
              <Text size="sm">{t('uiStrings.importReady')}</Text>
            )}

            <Group justify="flex-end">
              <Button variant="default" onClick={close}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={!isApplicable(report) || file === null}
                loading={applyLoading}
                onClick={() => {
                  // ⛔ B149: the spinner (`usePendingLoading`) turns on only after 100 ms, and while the write is in flight or
                  // the catalogue is being re-read, the button is active — a second click sent a second write of the same file.
                  if (file === null || lang === null || apply.isPending) return;
                  apply.mutate({ lang, file });
                }}
              >
                {t('import.apply')}
              </Button>
            </Group>
          </Stack>
        )}
      </Modal>
    </>
  );
}

