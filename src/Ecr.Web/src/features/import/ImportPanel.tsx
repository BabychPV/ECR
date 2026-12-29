import { useEffect, useRef, useState, type JSX } from 'react';
import { Alert, Badge, Button, Checkbox, Group, Modal, Stack, Table, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type {
  ImportApplyRequest,
  ImportChange,
  ImportOverwriteRow,
  ImportPreview,
  ImportRejection,
  JobAcceptedResponse,
  PatchCellsResponse,
} from '@/api/types';
import { denyText } from '@/features/grid/permissions';
import { useOpenerFocusReturn } from '@/features/projects/useOpenerFocusReturn';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { invalidateSlices } from '@/features/grid/sliceCache';
import { followRecalculation } from '@/features/grid/useCellPatch';
import { followImportJob } from './followImportJob';
import { SplitCellsAlert, hideSplitLeft, showSplitLeft, splitKey } from './SplitCells';
import { withSheetBusyRetry } from './applyBusyRetry';
import { calculationResults } from '@/features/methodologies/api';
import { RecalculateHintId, calculationResultsKey } from '@/features/methodologies/calculationResultsKey';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { useDurationIndicator } from '@/shared/ui/useDurationIndicator';
import { DurationProgress } from '@/shared/ui/DurationProgress';
import { t } from '@/shared/i18n';
import { ComparedValue } from '@/shared/ui/ComparedValue';
import { useSettledAction } from '@/features/grid/settleEdits';
import { localized } from '@/shared/i18n/localized';

const PeriodStateKeys: ReadonlySet<string> = new Set([
  'deny.PeriodClosed',
  'deny.DocumentSubmitted',
  'deny.DocumentApproved',
]);

/** Codes of columns rejected by the period state (unique, in order of appearance); empty — there is no such rejection. */
function periodRejectedColumns(rejected: readonly ImportRejection[]): string[] {
  const codes = rejected
    .filter((r) => r.messageKey != null && PeriodStateKeys.has(r.messageKey))
    .map((r) => r.columnCode);

  return [...new Set(codes)];
}

/** Where to import. */
export interface ImportPanelProps {
  /** Document. */
  documentId: number;
  /** Period — after applying, exactly its slices are re-read. */
  periodKey: number;

  /**
   * ✎ UI-14: `false` — no own button, the file selection opens the «More»
   * menu item via `openRef` (mockup: «Import from Excel…» in the menu). The component
   * stays mounted outside the menu: it holds the file field, progress and the review
   * dialog, while the menu unmounts its content as soon as it closes.
   */
  withTrigger?: boolean;

  /**
   * Where to put «open the file picker». `returnTo` — where to return focus
   * after the review (the «More» button: the menu item is already unmounted by then).
   */
  openRef?: { current: ((returnTo?: HTMLElement | null) => void) | null };
}

/**
 * Import with a **mandatory diff review** (`FR-4.3`, module 6.10).
 *
 * ⛔ The review is not a wizard step that can be skipped but the very mechanism
 * of protection. An Excel sheet applied without review silently overwrites
 * someone else's work: the operator sees their own numbers, while the database holds someone else's, and
 * finds out a month later from a reconciliation. That is why there are two calls here, not one,
 * and the second accepts **the token of the first**: only what was shown can be applied.
 *
 * ⚠ Both actions had no consumer in the interface until the audit (`A7-39`) —
 * i.e. the whole import module existed on the server and was unreachable.
 */
export function ImportPanel({
  documentId,
  periodKey,
  withTrigger = true,
  openRef,
}: ImportPanelProps): JSX.Element {
  const queryClient = useQueryClient();
  const picker = useRef<HTMLInputElement>(null);
  const [preview, setPreviewState] = useState<ImportPreview | null>(null);

  // ✎ AN-114 (D-338): the person's decision about rows changed by someone after the export
  // of the workbook — keys of rows to «overwrite» and consent to apply the rest without
  // unmarked ones. They belong to ONE review: a new review starts from zero.
  const [overwrite, setOverwrite] = useState<ReadonlySet<string>>(() => new Set());
  const [skipRest, setSkipRest] = useState(false);
  // fx-import-split-month: divided cells the person agreed to clear together with their parts.
  const [clearSplits, setClearSplits] = useState<ReadonlySet<string>>(() => new Set());
  const setPreview = (next: ImportPreview | null): void => {
    setPreviewState(next);
    setOverwrite(new Set());
    setSkipRest(false);
    setClearSplits(new Set());
  };

  // ⛔ T3-05: after Esc in the review dialog focus fell on `BODY`. The dialog opens after the file has been CHOSEN
  // in the system window, when Mantine remembers not the button but `body`. The opener is captured
  // at the moment of the click on the button and gets focus back as soon as the review is closed (by any path).
  const { remember, restore } = useOpenerFocusReturn();
  const wasOpen = useRef(false);
  useEffect(() => {
    if (preview !== null) {
      wasOpen.current = true;
    } else if (wasOpen.current) {
      wasOpen.current = false;
      restore();
    }
  }, [preview, restore]);

  const load = useMutation({
    mutationFn: (file: File) => {
      const form = new FormData();

      // ⚠ The field name is `file`: that is exactly the name of the `IFormFile file` parameter
      // in the controller. Any other gives 400 with an empty body, and the cause
      // looks like «the file did not fit».
      form.append('file', file);

      return apiFetch<ImportPreview>(`/api/v1/documents/${documentId}/import/preview`, {
        method: 'POST',
        body: form,
      });
    },
    onSuccess: setPreview,
    onError: showApiError,
  });

  const apply = useMutation({
    // ⛔ Z1-02: `409 sheetBeingSubmitted` is transient, the apply is repeated by itself (`applyBusyRetry.ts`).
    mutationFn: (request: ImportApplyRequest) =>
      withSheetBusyRetry(() =>
        apiFetch<PatchCellsResponse | JobAcceptedResponse>(`/api/v1/documents/${documentId}/import/apply`, {
          method: 'POST',
          body: JSON.stringify(request),
        }),
      ),
    onSuccess: async (result) => {
      // Taken before the preview closes: the message after the import repeats what the workbook did NOT write.
      const notWritten = leftSplits;
      hideSplitLeft();

      // ⛔ F-01: above the threshold (`LargeImportThreshold`, 2000 cells) the server
      // responds `202` with a `jobId` — the import is NOT APPLIED YET. «Imported»
      // here would be untrue: the slices would be re-read before the write, and the person
      // would decide the changes are already in the document. The result is in «My tasks».
      if (isQueued(result)) {
        setPreview(null);
        // F318: neither the message nor the following of the job waits for the list of jobs.
        void queryClient.invalidateQueries({ queryKey: ['jobs'] });
        showDone(t('import.queued'));

        // ⛔ `G1-07`: when the job finishes, the document slices are re-read —
        // otherwise the grid would show data from BEFORE the import, and edits to the imported
        // rows would get `409` on the person's own change. Tracking lives outside the
        // component: the panel may unmount before the job finishes.
        void followImportJob(queryClient, result.jobId, documentId, periodKey).then((outcome) => {
          if (outcome === 'succeeded' && notWritten.length > 0) showSplitLeft(notWritten, { documentId, periodKey });
        });
        return;
      }

      // The table slices are re-read entirely: the import touches rows that are not
      // on screen, and a partial refresh would show half of the changes.
      //
      // ⛔ `CL-02`: but «entirely» means the tables of THIS document in THIS period,
      // not a prefix match on `['table-slice']`, which caught every
      // mounted slice of the application. The remaining slices are marked stale
      // without any request — they are re-read when they are shown.
      await invalidateSlices(queryClient, { documentId, periodKey });
      await refreshAfterDataChange(queryClient, documentId, { kind: 'period', periodKey });

      // ⛔ W-1 (audit 2026-11): the workbook queued a formula job — computed columns are re-read when it
      // COMPLETES (the same follower outside the component as after a cell edit, N-1; the panel may already
      // be unmounted). Until then the slices were re-read only BEFORE the recalculation and showed old computed values.
      const recalcJobId = result.recalculationJobId;
      if (typeof recalcJobId === 'string' && recalcJobId.length > 0) {
        followRecalculation(queryClient, recalcJobId, documentId, periodKey);
      }

      setPreview(null);
      if (notWritten.length > 0) showSplitLeft(notWritten, { documentId, periodKey });
      else showDone(t('import.applied'));

      // ⚠ P3: recalculation after Apply — formulas only (`recalculationJobId`).
      // The import itself does not recalculate methodology numbers: the changed input leaves them
      // stale, and the person saw «Imported» without a single word that the report
      // still counts old inputs. The hint follows the server's truth (`isStale`), not
      // the client's guess about which columns the methodology reads.
      // One toast per type: the id removes a duplicate on repeated imports; the results panel also dismisses it.
      notifications.hide(RecalculateHintId);
      if (await calculationResultsStale(queryClient, documentId, periodKey)) {
        notifications.show({
          id: RecalculateHintId,
          color: 'statusWarning',
          title: t('import.recalculateTitle'),
          message: t('import.recalculateHint', { action: t('workflow.recalculate') }),
          autoClose: false,
          closeButtonProps: notificationCloseButtonProps,
        });
      }
    },
    // ⚠ A row version conflict (`ECR-CELL-0409`) means that between the review and
    // the apply someone changed the same cells. The batch is rejected entirely —
    // partial apply is forbidden (`B04` §2.3).
    onError: showApiError,
  });

  /*
   * ⚠ `FR-14.26`: parsing the workbook and applying take from tens of milliseconds
   * to several seconds — depending on file size. Before, the button turned on a spinner
   * from the first millisecond (flicker on a fast file) and said nothing on a
   * slow one. Now: up to 100 ms — nothing, then — the button state, from 1 s —
   * text. Above the `LargeImportThreshold` threshold the server itself goes to the background (`202`).
   */
  const loadPhase = useDurationIndicator(load.isPending);
  const applyPhase = useDurationIndicator(apply.isPending);
  // AN-28 P2-2: Apply with the same previewToken - only one, and also for the duration of saving what was typed.
  const settled = useSettledAction(apply.isPending);

  /** File selection: first remember where to return focus. */
  const pick = (returnTo?: HTMLElement | null): void => {
    returnTo?.focus({ preventScroll: true });
    // ⛔ For the first 100 ms the button is not in the `loading` state (`FR-14.26`), so
    // a repeated press is cut off by the handler, not by the button's appearance.
    remember();
    if (!load.isPending) picker.current?.click();
  };

  useEffect(() => {
    if (openRef === undefined) return undefined;
    openRef.current = pick;

    return () => {
      if (openRef.current === pick) openRef.current = null;
    };
  });

  // ✎ AN-114 (D-338): the rejection «row changed after the export» is not a file defect but a
  // person's decision: overwrite someone else's with their own or leave someone else's. Such rows go in a separate
  // section and do not block Apply once each is decided (marked or deliberately
  // left by consenting to «apply the rest»). The server applies only the review plan:
  // conflicting rows without a mark are not in it, the rest are.
  // ✎ P1 12.11 (coordinator's decision): a computed cell changed in the workbook is a warning, not a rejection: the value
  // from the file is not applied, the rest of the workbook is. A separate list, Apply is not blocked (the server does not count them as rejections either).
  const rejected = preview?.rejected.filter((r) => !isRowConflict(r) && !isCalculatedSkip(r)) ?? [];
  const skipped = preview?.rejected.filter(isCalculatedSkip) ?? [];
  const conflictRows = preview === null ? [] : rowConflicts(preview);
  const unresolved = conflictRows.filter((row) => !overwrite.has(row.key)).length;
  const overwriteRows: ImportOverwriteRow[] = conflictRows
    .filter((row) => overwrite.has(row.key))
    .map((row) =>
      // ✎ B27: the instance — so that the server overwrites only the marked sheet copy.
      row.tableInstanceId !== null
        ? { tableCode: row.tableCode, rowKey: row.rowKey, tableInstanceId: row.tableInstanceId }
        : { tableCode: row.tableCode, rowKey: row.rowKey },
    );

  const splitCells = preview?.splitCells ?? [];
  const leftSplits = splitCells.filter((cell) => !clearSplits.has(splitKey(cell)));
  const clearedCells: ImportOverwriteRow[] = splitCells
    .filter((cell) => clearSplits.has(splitKey(cell)))
    .map((cell) => ({
      tableCode: cell.tableCode ?? '',
      rowKey: cell.rowKey,
      tableInstanceId: cell.tableInstanceId ?? null,
      columnCode: cell.columnCode,
    }));
  const marks = [...overwriteRows, ...clearedCells];

  const periodColumns = periodRejectedColumns(rejected);
  const blocked = (preview?.conflicts.length ?? 0) > 0 || rejected.length > 0;
  const undecided = unresolved > 0 && !skipRest;
  const nothingToApply = (preview?.changes.length ?? 0) === 0 && marks.length === 0;
  const rounded = preview?.changes.filter(isRounded) ?? [];

  const toggleOverwrite = (key: string, checked: boolean): void => {
    setOverwrite((current) => {
      const next = new Set(current);
      if (checked) next.add(key);
      else next.delete(key);
      return next;
    });
  };

  const toggleSplit = (key: string, checked: boolean): void => {
    setClearSplits((current) => {
      const next = new Set(current);
      if (checked) next.add(key);
      else next.delete(key);
      return next;
    });
  };

  return (
    <>
      {/* ⚠ A hidden `input[type=file]` behind the button: the native element
          cannot be styled, but it is what gives the file picker dialog and
          works from the keyboard. The button merely clicks it. */}
      <input
        ref={picker}
        type="file"
        accept=".xlsx"
        hidden
        aria-hidden="true"
        tabIndex={-1}
        onChange={(event) => {
          const file = event.currentTarget.files?.[0];
          if (file !== undefined) load.mutate(file);

          // The reset allows choosing THE SAME file a second time: without it
          // a repeated choice does not fire `change`, and the button «does not work».
          event.currentTarget.value = '';
        }}
      />

      {withTrigger && (
        <Button variant="default" loading={loadPhase !== 'none'} onClick={() => pick()}>
          {t('import.pick')}
        </Button>
      )}

      <DurationProgress phase={loadPhase} label={t('common.loading')} />

      <Modal
        opened={preview !== null}
        onClose={() => setPreview(null)}
        title={t('import.title')}
        size="xl"
      >
        {preview !== null && (
          <Stack gap="sm">
            <Group gap="xs">
              <Badge variant="light">{t('import.changes', { count: preview.changes.length })}</Badge>
              {preview.conflicts.length > 0 && (
                <Badge color="statusWarning">
                  {t('import.conflicts', { count: preview.conflicts.length })}
                </Badge>
              )}
              {conflictRows.length > 0 && (
                <Badge color="statusWarning" variant="light">
                  {t('import.overwriteRows', { count: conflictRows.length })}
                </Badge>
              )}
              {rejected.length > 0 && (
                <Badge color="statusError">{t('import.rejected', { count: rejected.length })}</Badge>
              )}
              {rounded.length > 0 && (
                <Badge color="statusWarning" variant="light">
                  {t('import.rounded', { count: rounded.length })}
                </Badge>
              )}
            </Group>

            {blocked && (
              // ⛔ Apply is blocked entirely, not «we apply the rest».
              // Partial apply is forbidden at the API level, and imitating
              // it here would mean showing success where the server will refuse.
              <Alert color="statusWarning" title={t('import.blockedTitle')}>
                {t('import.blockedHint')}
              </Alert>
            )}

            {periodColumns.length > 0 && (
              // ✎ PM-UI-IMPORT-REJECT-BANNER: a rejection by period state of a month column rejects the WHOLE package
              // («all or nothing», p53-monthcol), not only the named cells. There is no flag in the response, so the
              // indicator is the rejection reason `deny.PeriodClosed/DocumentSubmitted/DocumentApproved`.
              <Alert color="statusError" title={t('import.preview.packageRejected')} data-testid="import-package-rejected">
                {t('import.preview.packageRejectedHint', { columns: periodColumns.join(', ') })}
              </Alert>
            )}

            {(preview.warnings ?? []).length > 0 && (
              // ✎ AN-118 (R1-02): a warning about the workbook as a whole is not a rejection,
              // apply remains available; the text is by a key from the catalogue
              // (`import.outdatedWorkbook` — a workbook without row versions and fingerprints).
              <Alert color="statusWarning" title={t('import.warningsTitle')}>
                <Stack gap="xs">
                  {(preview.warnings ?? []).map((key) => (
                    <Text key={key} size="sm">
                      {/* The keys are literals (guard EndpointCoverageTests): the server sends only these two
                          (ImportMessageKeys); an unknown key — a generic heading. */}
                      {key === 'import.outdatedWorkbook'
                        ? t('import.outdatedWorkbook')
                        : key === 'import.otherPeriodsNotCompared'
                          ? t('import.otherPeriodsNotCompared')
                          : t('import.warningsTitle')}
                    </Text>
                  ))}
                </Stack>
              </Alert>
            )}

            {preview.changes.length === 0 && !blocked && conflictRows.length === 0 && splitCells.length === 0 && (
              <Text size="sm">{t('import.noChanges')}</Text>
            )}

            {splitCells.length > 0 && (
              <SplitCellsAlert
                cells={splitCells}
                marked={clearSplits}
                onMark={toggleSplit}
                show={show}
                onOpen={nothingToApply ? () => setPreview(null) : null}
                scope={{ documentId, periodKey }}
              />
            )}

            {conflictRows.length > 0 && (
              <Alert color="statusWarning" title={t('import.overwriteTitle')}>
                <Stack gap="sm">
                  <Text size="sm">{t('import.overwriteHint')}</Text>
                  {conflictRows.map((row) => (
                    <Stack key={row.key} gap="xs" data-testid="import-conflict-row">
                      <Checkbox
                        checked={overwrite.has(row.key)}
                        onChange={(event) => toggleOverwrite(row.key, event.currentTarget.checked)}
                        label={`${t('import.overwriteRow')} — ${row.table} · ${row.rowKey}`}
                      />
                      <Table withTableBorder aria-label={`${row.table} · ${row.rowKey}`}>
                        <Table.Thead>
                          <Table.Tr>
                            <Table.Th>{t('import.column')}</Table.Th>
                            <Table.Th>{t('import.excelCell')}</Table.Th>
                            <Table.Th>{t('import.theirs')}</Table.Th>
                            <Table.Th>{t('import.mine')}</Table.Th>
                          </Table.Tr>
                        </Table.Thead>
                        <Table.Tbody>
                          {row.cells.map((cell) => (
                            <Table.Tr key={cell.columnCode}>
                              <Table.Td title={cell.columnCode}>{cell.column}</Table.Td>
                              <Table.Td>{show(cell.excelCell)}</Table.Td>
                              <Table.Td><ComparedValue text={show(cell.theirs)} against={show(cell.mine)} /></Table.Td>
                              <Table.Td><ComparedValue text={show(cell.mine)} against={show(cell.theirs)} /></Table.Td>
                            </Table.Tr>
                          ))}
                        </Table.Tbody>
                      </Table>
                    </Stack>
                  ))}
                  {unresolved > 0 && (
                    // ⚠ An unmarked row is not «forgotten» but «leave someone else's»: this is
                    // also a decision, and the person accepts it explicitly, not by silence.
                    <Checkbox
                      checked={skipRest}
                      onChange={(event) => setSkipRest(event.currentTarget.checked)}
                      label={t('import.overwriteSkip')}
                    />
                  )}
                </Stack>
              </Alert>
            )}

            {skipped.length > 0 && (
              <Alert color="statusWarning" title={t('import.calculatedSkippedTitle')} data-testid="import-calculated-skipped">
                <Stack gap="xs">
                  <Text size="sm">{t('import.calculatedSkippedHint')}</Text>
                  <Table withTableBorder aria-label={t('import.calculatedSkippedTitle')}>
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th>{t('import.table')}</Table.Th>
                        <Table.Th>{t('import.row')}</Table.Th>
                        <Table.Th>{t('import.column')}</Table.Th>
                        <Table.Th>{t('import.excelCell')}</Table.Th>
                        <Table.Th>{t('import.reason')}</Table.Th>
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {skipped.map((rejection) => (
                        <Table.Tr
                          key={`${sheetOf(rejection)}:${rejection.tableCode ?? ''}:${rejection.excelCell ?? rejection.rowKey}:${rejection.columnCode}`}
                        >
                          <Table.Td>{tableOf(rejection)}</Table.Td>
                          <Table.Td>{rejection.rowKey}</Table.Td>
                          <Table.Td title={rejection.columnCode}>{columnOf(rejection)}</Table.Td>
                          <Table.Td>{show(rejection.excelCell)}</Table.Td>
                          <Table.Td>{rejectionText(rejection)}</Table.Td>
                        </Table.Tr>
                      ))}
                    </Table.Tbody>
                  </Table>
                </Stack>
              </Alert>
            )}

            {rounded.length > 0 && (
              // ⚠ FR-9.16b: the import rounds the number to the column's `Scale` (from zero) —
              // what is written will not be what stands in the workbook. The person sees this BEFORE
              // apply, as a separate list: among thousands of changes a mark in
              // a row is easily lost, and exactly these cells are worth checking against the file.
              <Alert color="statusWarning" title={t('import.roundedTitle')}>
                <Stack gap="xs">
                  <Text size="sm">{t('import.roundedHint')}</Text>
                  <Table withTableBorder aria-label={t('import.roundedTitle')}>
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th>{t('import.table')}</Table.Th>
                        <Table.Th>{t('import.row')}</Table.Th>
                        <Table.Th>{t('import.column')}</Table.Th>
                        <Table.Th>{t('import.inFile')}</Table.Th>
                        <Table.Th>{t('import.becomes')}</Table.Th>
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {rounded.map((change) => (
                        <Table.Tr key={keyOf(change)}>
                          <Table.Td>{tableOf(change)}</Table.Td>
                          <Table.Td>{change.rowKey}</Table.Td>
                          <Table.Td title={change.columnCode}>{columnOf(change)}</Table.Td>
                          <Table.Td><ComparedValue text={show(change.roundedFrom)} /></Table.Td>
                          <Table.Td><ComparedValue text={show(change.newValue)} /></Table.Td>
                        </Table.Tr>
                      ))}
                    </Table.Tbody>
                  </Table>
                </Stack>
              </Alert>
            )}

            {preview.changes.length > 0 && (
              <Table striped withTableBorder className="ecr-sticky-head">
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('import.table')}</Table.Th>
                    <Table.Th>{t('import.row')}</Table.Th>
                    <Table.Th>{t('import.column')}</Table.Th>
                    <Table.Th>{t('import.was')}</Table.Th>
                    <Table.Th>{t('import.becomes')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {preview.changes.map((change) => (
                    <Table.Tr key={keyOf(change)}>
                      <Table.Td>{tableOf(change)}</Table.Td>
                      <Table.Td>{change.rowKey}</Table.Td>
                      <Table.Td title={change.columnCode}>{columnOf(change)}</Table.Td>
                      <Table.Td><ComparedValue text={show(change.oldValue)} against={show(change.newValue)} /></Table.Td>
                      <Table.Td>
                        <ComparedValue text={show(change.newValue)} against={show(change.oldValue)} />
                        {isRounded(change) && (
                          // ⚠ The mark carries the number from the file as text, not only as
                          // a hint: a hint is read neither by a screen reader nor by
                          // a person looking at a screenshot.
                          <Badge ml="xs" size="xs" color="statusWarning" variant="outline">
                            {t('import.roundedMark', { value: show(change.roundedFrom) })}
                          </Badge>
                        )}
                        {change.replacesFormula === true && (
                          // ✎ D-461: the value will land as MANUAL instead of the formula (journal reason — «Excel import»);
                          // an empty value in such a cell — returns the formula. The mark is a word, not a colour.
                          <Badge
                            ml="xs"
                            size="xs"
                            color="brand"
                            variant="outline"
                            tt="none"
                            title={isFormulaRestore(change) ? t('import.restoresFormulaHint') : t('import.replacesFormulaHint')}
                            data-import-replaces-formula={isFormulaRestore(change) ? 'restore' : 'override'}
                          >
                            {isFormulaRestore(change) ? t('import.restoresFormula') : t('import.replacesFormula')}
                          </Badge>
                        )}
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            )}

            {rejected.length > 0 && (
              <Table striped withTableBorder>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t('import.table')}</Table.Th>
                    <Table.Th>{t('import.row')}</Table.Th>
                    <Table.Th>{t('import.column')}</Table.Th>
                    <Table.Th>{t('import.excelCell')}</Table.Th>
                    <Table.Th>{t('import.reason')}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {rejected.map((rejection) => (
                    <Table.Tr
                      key={`${sheetOf(rejection)}:${rejection.tableCode ?? ''}:${rejection.excelCell ?? rejection.rowKey}:${rejection.columnCode}`}
                    >
                      <Table.Td>{tableOf(rejection)}</Table.Td>
                      <Table.Td>{rejection.rowKey}</Table.Td>
                      <Table.Td title={rejection.columnCode}>{columnOf(rejection)}</Table.Td>
                      {/* ⚠ P3: the workbook cell address — a separate column in every
                          rejection: row key `R17` cannot be found in Excel, `F23` — in one
                          jump. Outside table rows (`V-10`) it is the only
                          landmark; a dash — rejection of the whole table. */}
                      <Table.Td>{show(rejection.excelCell)}</Table.Td>
                      {/* ⛔ T3-06: the technical reason code (`ECR-CELL-0422`) is NOT in the human sentence, but not
                          lost for support either: a separate small line under the text (selectable and
                          copyable). The raw messageKey is not shown. */}
                      <Table.Td>
                        {rejectionText(rejection)}
                        <Text size="xs" c="dimmed" data-testid="import-reason-code">
                          {rejection.reasonCode}
                        </Text>
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            )}

            <Group justify="flex-end">
              <DurationProgress phase={applyPhase} label={t('grid.saving')} />
              <Button variant="default" onClick={() => setPreview(null)}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={blocked || undecided || nothingToApply}
                loading={applyPhase !== 'none' || settled.settling}
                onClick={() =>
                  settled.run(() =>
                    apply.mutateAsync(
                      marks.length > 0
                        ? { previewToken: preview.previewToken, overwriteRows: marks }
                        : { previewToken: preview.previewToken },
                    ),
                  )
                }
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

/** Key of the rejection «row changed after export» (D1-02, AN-103). */
const RowChangedSinceExport = 'err.ECR-CELL-0409.importRowChangedSinceExport';

/** Whether the rejection is a «row changed after export» conflict that the person can overwrite. */
function isRowConflict(rejection: ImportRejection): boolean {
  return rejection.messageKey === RowChangedSinceExport;
}

/**
 * ✎ P1 12.11: a computed cell that the workbook changed (`importCalculated`) or that the system recalculated after export
 * (`importCalculatedStale`) — a warning: the value from the file is not applied, Apply is available.
 */
function isCalculatedSkip(rejection: ImportRejection): boolean {
  return (
    rejection.messageKey === 'err.ECR-CELL-4221.importCalculated' ||
    rejection.messageKey === 'err.ECR-CELL-4221.importCalculatedStale'
  );
}

/** Cell of a conflicting row: the current (someone else's) value and the value from the workbook. */
interface ConflictCell {
  readonly columnCode: string;
  readonly column: string;
  readonly excelCell: string | null | undefined;
  readonly theirs: unknown;
  readonly mine: unknown;
}

/** Row changed by someone after the workbook export, with its cells (AN-114). */
interface RowConflict {
  readonly key: string;
  readonly tableCode: string;
  readonly rowKey: string;
  /** ✎ B27: table instance (sheet copy) that the mark overwrites; `null` — a plan from before B27. */
  readonly tableInstanceId: number | null;
  readonly table: string;
  readonly cells: ConflictCell[];
}

/**
 * Conflicting review rows: «changed after export» rejections, grouped by
 * table and row, with values from `overwritable` (current someone else's — `oldValue`,
 * from the workbook — `newValue`).
 *
 * ⚠ A row, not a cell: the conflict is determined by the row version, and the server overwrites
 * the row entirely (`ImportApplyRequest.overwriteRows`).
 */
function rowConflicts(preview: ImportPreview): RowConflict[] {
  const values = new Map<string, ImportChange>();
  for (const change of preview.overwritable) values.set(keyOf(change), change);

  const rows = new Map<string, RowConflict>();
  for (const rejection of preview.rejected) {
    if (!isRowConflict(rejection)) continue;

    // ✎ B27: the overwrite row — by table, key AND instance: the same table with the same key stands on
    // «Vessel 1» and «Vessel 2», and the mark of one must overwrite only it (`ImportOverwriteRow.tableInstanceId`).
    const tableCode = rejection.tableCode ?? '';
    const tableInstanceId = rejection.tableInstanceId ?? null;
    const key = `${tableCode}:${rejection.rowKey}:${tableInstanceId ?? ''}`;
    let row = rows.get(key);
    if (row === undefined) {
      row = { key, tableCode, rowKey: rejection.rowKey, tableInstanceId, table: tableOf(rejection), cells: [] };
      rows.set(key, row);
    }

    const value = values.get(keyOf(rejection));
    row.cells.push({
      columnCode: rejection.columnCode,
      column: columnOf(rejection),
      excelCell: rejection.excelCell,
      theirs: value?.oldValue,
      mine: value?.newValue,
    });
  }

  return [...rows.values()];
}

/**
 * Change row key: sheet copy + table + row + column (`R1`/`C1` are the same in different tables, and the table is
 * the same on «Vessel 1» and «Vessel 2», B20).
 */
function keyOf(item: ImportChange | ImportRejection): string {
  return `${sheetOf(item)}:${item.tableCode ?? ''}:${item.rowKey}:${item.columnCode}`;
}

/**
 * Whether the import rounded the number from the workbook to the column's `Scale` (FR-9.16b).
 *
 * ⚠ `null`/absent field — not rounded: that is also how a plan saved before the
 * field appeared arrives.
 */
function isRounded(change: ImportChange): boolean {
  return change.roundedFrom !== null && change.roundedFrom !== undefined;
}

/**
 * ✎ D-461: a change in a cell with a manual value instead of a formula, where the workbook sent empty — returns the formula
 * (server: «`NewValue = null` in such a cell — returns the formula»).
 */
function isFormulaRestore(change: ImportChange): boolean {
  return change.newValue === null || change.newValue === undefined || change.newValue === '';
}

/**
 * Whether the document's methodology numbers became stale after the apply (P3).
 *
 * ⚠ A read refusal (no right, network) is not stale: the hint here
 * is optional, and an error about it after a successful import would read as
 * a failure of the import itself.
 */
async function calculationResultsStale(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
): Promise<boolean> {
  try {
    const results = await queryClient.fetchQuery({
      queryKey: calculationResultsKey(documentId, periodKey),
      queryFn: () => calculationResults(documentId, periodKey),
    });

    return results.some((result) => result.isStale);
  } catch {
    return false;
  }
}

/** Whether the apply response is «queued», not a ready result. */
function isQueued(result: PatchCellsResponse | JobAcceptedResponse): result is JobAcceptedResponse {
  return 'jobId' in result && typeof result.jobId === 'string' && result.jobId !== '';
}

/**
 * Cell value in the diff table.
 *
 * ⚠ Emptiness is shown with a dash, not an empty place: «was empty —
 * becomes 12» and «was 12 — becomes empty» must look like changes, not like
 * half a row.
 */
function show(value: unknown): string {
  if (value === null || value === undefined || value === '') return '—';

  return trimFractionZeros(String(value));
}

/**
 * Removes trailing zeros of the fractional part: a decimal(25,16) column returns
 * 1.5000000000000000, and in the import list that is sixteen digits of noise instead of the
 * number the person checks against the workbook (P3, walk3 2026-10-01). Display only:
 * the value in the request does not change; an integer and a non-number stay as is.
 */
export function trimFractionZeros(text: string): string {
  return /^-?\d+\.\d+$/.test(text) ? text.replace(/\.?0+$/, '') : text;
}
/**
 * Table of a list row — by name in the interface language, and when there is no name, by code.
 *
 * ⛔ `V-10`: in the template's 91 tables row and column keys are the same
 * (`R1`/`C1`), so «R1 · C1 · 5 → 6» without a table does not say WHERE the number will change.
 * A dash — only for a plan built before this change (the field did not exist yet).
 */
function tableNameOf(item: ImportChange | ImportRejection): string {
  const name = localized(item.tableNameL10n);

  return name !== '' ? name : (item.tableCode ?? '—');
}

/**
 * Table of a list row together with the sheet copy: «Vessel 2 · Vessel data».
 *
 * ✎ B20 (F13 #829, C-3): in a sheet group with copies the same table stands on every copy, and the table name alone did not
 * say WHICH sheet will change or be rejected («Vessel 1» or «Vessel 2»). The sheet name is given by the server by the rule
 * `SheetCopyNaming`; if it is absent (a sheet without copies, a plan from before this change) — only the table, as before.
 */
function tableOf(item: ImportChange | ImportRejection): string {
  const sheet = sheetOf(item);
  const table = tableNameOf(item);

  return sheet !== '' ? `${sheet} · ${table}` : table;
}

/** Column of a list row by the name over it in the table; the code only when there is no name (a refusal of the whole table). */
function columnOf(item: ImportChange | ImportRejection): string {
  const name = localized(item.columnNameL10n);

  return name !== '' ? name : item.columnCode;
}

/** Sheet-copy name of a list row in the interface language; empty — a sheet without copies. */
function sheetOf(item: ImportChange | ImportRejection): string {
  return localized(item.sheetNameL10n);
}

/**
 * Rejection reason in the interface language — by the rejection's `messageKey`.
 *
 * ⛔ `V-10`: before that `rejection.message` stood here — a ready Ukrainian sentence
 * from the server («Правило доступу: лише читання.») regardless of the interface language.
 * `message` remains diagnostics for the journal and is no longer shown here.
 *
 * ⚠ Literals, not `t(rejection.messageKey)`: the guard
 * `EndpointCoverageTests.Кожен_рядок_якого_просить_клієнт_є_в_каталозі`
 * checks only literal keys. A rights rejection (`deny.<reason>`) takes
 * THE SAME text as the hint of a grey grid cell (`denyText`).
 */
function rejectionText(rejection: ImportRejection): string {
  const key = rejection.messageKey ?? '';

  switch (key) {
    case 'err.ECR-CELL-4221.importCalculated':
      return t('err.ECR-CELL-4221.importCalculated');
    // ⚠ P3: the cell was not changed — the system recalculated it after the export.
    case 'err.ECR-CELL-4221.importCalculatedStale':
      return t('err.ECR-CELL-4221.importCalculatedStale');
    // ⛔ D1-02: the row was changed in the database after the workbook export — a conflict, not an overwrite.
    case 'err.ECR-CELL-0409.importRowChangedSinceExport':
      return t('err.ECR-CELL-0409.importRowChangedSinceExport');
    case 'err.ECR-ROW-0404.importNoRow':
      return t('err.ECR-ROW-0404.importNoRow');
    case 'err.ECR-ROW-0404.importOutsideRows':
      return t('err.ECR-ROW-0404.importOutsideRows');
    case 'err.ECR-CELL-0422.importIntegerDigits':
      return t('err.ECR-CELL-0422.importIntegerDigits');
    // ⛔ FR-9.16b: after rounding to `Scale` the number does not fit in `Precision`.
    case 'err.ECR-CELL-0422.importPrecision':
      return t('err.ECR-CELL-0422.importPrecision');
    // RC5: text longer than the storage column — in the review, not a 422 on Apply.
    case 'err.ECR-CELL-0422.importValueTooLong':
      return t('err.ECR-CELL-0422.importValueTooLong');
    case 'err.ECR-IMP-0422.importInstanceMissing':
      return t('err.ECR-IMP-0422.importInstanceMissing');
    case 'err.ECR-IMP-0422.importTableMissing':
      return t('err.ECR-IMP-0422.importTableMissing');
    // ⛔ Y5-04: the table sheet was renamed or deleted in Excel — a table rejection, not a 500.
    case 'err.ECR-IMP-0422.importSheetMissing':
      return t('err.ECR-IMP-0422.importSheetMissing');
    // ⛔ Y5-01: the table rows or columns were sorted, inserted or deleted in Excel —
    // values would land in other rows, so the table is rejected entirely.
    case 'err.ECR-IMP-0422.importLayoutChanged':
      return t('err.ECR-IMP-0422.importLayoutChanged');
    // ⛔ F-06: a type rejection — in the review, not a 422 on Apply.
    case 'err.ECR-CELL-0422.importExpectsNumber':
      return t('err.ECR-CELL-0422.importExpectsNumber');
    case 'err.ECR-CELL-0422.importRequiredEmptied':
      return t('err.ECR-CELL-0422.importRequiredEmptied');
    case 'err.ECR-CELL-0422.importExpectsInteger':
      return t('err.ECR-CELL-0422.importExpectsInteger');
    case 'err.ECR-CELL-0422.importExpectsBoolean':
      return t('err.ECR-CELL-0422.importExpectsBoolean');
    case 'err.ECR-CELL-0422.importExpectsDate':
      return t('err.ECR-CELL-0422.importExpectsDate');
    // ⛔ Z3-02: a date with the day or month first (4/1/2024, 01-04-2024) — with advice to use YYYY-MM-DD.
    case 'err.ECR-CELL-0422.importAmbiguousDate':
      return t('err.ECR-CELL-0422.importAmbiguousDate');
    case 'err.ECR-CELL-0422.importExpectsIdentifier':
      return t('err.ECR-CELL-0422.importExpectsIdentifier');
    // Permits PRMG: the permit number coincides across several types of the column group - write «number — type».
    case 'err.ECR-CELL-0422.importAmbiguousPermitNumber':
      return t('err.ECR-CELL-0422.importAmbiguousPermitNumber');
    // ⛔ Y5-03: a reference-book record that the apply would reject (C7) — in the review.
    case 'err.ECR-CELL-4223.importDeletedEntry':
      return t('err.ECR-CELL-4223.importDeletedEntry');
    case 'err.ECR-CELL-4223.importInactiveEntry':
      return t('err.ECR-CELL-4223.importInactiveEntry');
    case 'err.ECR-CELL-4223.importEntryNotValidOnDate':
      return t('err.ECR-CELL-4223.importEntryNotValidOnDate');
    default:
      return (key.startsWith('deny.') ? denyText(key.slice('deny.'.length)) : null) ?? t('import.rejectedCell');
  }
}
