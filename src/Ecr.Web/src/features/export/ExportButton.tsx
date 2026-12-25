import { useEffect, useRef, useState, type JSX } from 'react';
import { Anchor, Button, Divider, Group, Loader, SegmentedControl, Text, VisuallyHidden } from '@mantine/core';
import './exportButton.css';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery } from '@tanstack/react-query';
import { apiEnqueue, apiFetch } from '@/api/client';
import type { ExportRequest, JobStatus } from '@/api/types';
import { jobRefetchInterval, outcomeOf } from '@/features/workflow/jobFollow';
import { notificationCloseButtonProps, showApiError } from '@/shared/ui/notify';
import { errorCodeText } from '@/shared/ui/problemText';
import { t } from '@/shared/i18n';
import { useSettledAction } from '@/features/grid/settleEdits';
import { ReadyFile } from './ReadyFile';
import { exportFormatOptions, type ExportFormat } from './exportFormat';

/** What to export and for which period. */
interface ExportButtonProps {
  /** Document. */
  documentId: number;
  /** Period. */
  periodKey: number;
  /** Workbook language; taken from the profile. */
  language: string;

  /**
   * ✎ UI-14: `false` — no own button or format switch; the export is
   * started by the «More» menu items (mockup: «Export to Excel» in the menu) via
   * `startRef`. While the file is being built — a compact «Building…» in place of the
   * button: job tracking and the toast with the link live here, so the
   * component stays mounted outside the menu.
   */
  withTrigger?: boolean;

  /** Where to put «start export in format». */
  startRef?: { current: ((format: ExportFormat) => void) | null };
}

// Formats and labels are in `exportFormat.ts` (document page menu without the button code, `D-132`).
export { exportFormatOptions, type ExportFormat } from './exportFormat';

/**
 * Label of the link to the finished file — BY THE FORMAT it was built in.
 *
 * ⛔ `V-10`: the link to the CSV ZIP archive and to JSON was labelled «Download the
 * workbook» — the person expected an Excel workbook and got an archive.
 *
 * ⚠ Literals, not a key composed from the format: the guard
 * `EndpointCoverageTests` checks only literal keys in the catalogue.
 */
function exportReadyLabel(format: ExportFormat): string {
  switch (format) {
    case 'csv':
      return t('document.exportReadyCsv');
    case 'json':
      return t('document.exportReadyJson');
    default:
      return t('document.exportReady');
  }
}

/**
 * Export to `.xlsx` together with a **link to the finished file**.
 *
 * ⛔ The build returns `202` with `jobId`, not a file: a workbook of 500×60×12
 * takes longer to build than any reasonable proxy timeout. But before the audit
 * that was where it ended — the screen showed «queued as
 * `4f2c…`», and **there was nothing to fetch the workbook with**: the address `GET /documents/{id}/export/{exportId}`
 * had no consumer in the client, and the jobs screen only knows `jobId`.
 * The user got a GUID and had nowhere to enter it.
 *
 * ⚠ The file key arrives in the progress message at 100 % — that is how
 * `ExcelExportJob` passes it. So the point here is not «show the jobId» but to wait for completion and
 * provide the link.
 *
 * ⚠ The link is a plain `<a>`, not a download through `fetch`: authentication
 * is cookie-based, and same-origin navigation carries it by itself. A wrapper via
 * `fetch` + `blob:` would give the same workbook at twice the cost and break «save
 * as» in the browser.
 *
 * ⛔ Q-234: job polling reuses `jobFollow.ts` (`pollInterval`,
 * `outcomeOf`) instead of its own copy of the rule. Before that this was exactly the copy
 * from which `jobFollow.ts` originated (the comment there referred directly to these lines as a
 * model) — but the button itself stayed on the old version and did not get the fix
 * for which the module was extracted: `outcomeOf` distinguishes «no response»
 * from «the response is a refusal» (`job.isError`, the same `Q-156` — `GET /jobs/{id}`
 * requires `System.ViewHealth`). The old condition `job.data?.state !== 'Failed'`
 * on a read refusal left `job.data` empty FOREVER: `building`
 * stayed `true`, `refetchInterval` saw `undefined` instead of `'Queued'` and
 * stopped polling — the button spun «Building…» forever, with no
 * message, and there was nothing to fetch the built file with. Not hypothetical: the same
 * trap that `outcomeOf` guards «Recalculate» against on `PeriodsPage` stood
 * unguarded right here next to it.
 */
export function ExportButton({
  documentId,
  periodKey,
  language,
  withTrigger = true,
  startRef,
}: ExportButtonProps): JSX.Element | null {
  const [jobId, setJobId] = useState<string | null>(null);

  // ⚠ Local state, not the URL: the format choice lives exactly as long as this
  // button (the document itself) is open, and choosing again after a page
  // reload is an acceptable price for not adding yet another URL parameter
  // for a switch that few people touch more than once per session.
  const [format, setFormat] = useState<ExportFormat>('xlsx');

  // ⚠ The format of the STARTED build — separate from the switch: a person can
  // switch the format while the file is being built, and the link label must
  // match the file they will receive, not the current switch position.
  // ⛔ AN-39/L8-19: the job is bound to the document/period FOR WHICH it was started. Switching to
  // another document (the component stays mounted) gave a link with the new id to the old document's workbook
  // and spun «Building…» on someone else's document.
  const [started, setStarted] = useState<{ documentId: number; periodKey: number; format: ExportFormat }>({
    documentId,
    periodKey,
    format: 'xlsx',
  });

  const start = useMutation({
    mutationFn: (target: { documentId: number; periodKey: number; format: ExportFormat }) =>
      apiEnqueue(`/api/v1/documents/${target.documentId}/export`, {
        format: target.format,
        includeFormulas: true,
        includeStyles: true,
        language,
        periodKey: target.periodKey,
      } satisfies ExportRequest),
    onSuccess: (job, target) => {
      setStarted(target);
      setJobId(job.jobId);
    },
    onError: showApiError,
  });

  const job = useQuery({
    queryKey: ['job', jobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId ?? '')}`),
    enabled: jobId !== null,
    refetchInterval: (query) => jobRefetchInterval(query),
    retry: false,
  });

  const outcome = jobId === null ? null : outcomeOf(job.data?.state, job.isError);
  const building =
    outcome === 'running' && started.documentId === documentId && started.periodKey === periodKey;
  // AN-28 P2-2: busy state and single-flight also for the duration of saving what was typed before export.
  const settled = useSettledAction(start.isPending || building);
  const running = start.isPending || building || settled.settling;

  // ⚠ The failure message — ONCE per job, not on every render:
  // `job.data` does not change after the final state, and without the `ref` guard
  // the toast would be shown again every time the component re-renders for
  // any other reason (e.g. a change of `periodKey` in a neighbouring select).
  const reported = useRef<string | null>(null);
  /** The job whose finished file the person has closed. */
  const [closed, setClosed] = useState<string | null>(null);
  // Without its own button the state stands in the page (the status line), and the finished file too: a notice lay over the buttons.
  const inFlow = !withTrigger && started.documentId === documentId;
  const exportKey = job.data?.message ?? '';

  useEffect(() => {
    if (jobId === null || outcome === null || outcome === 'running') return;
    if (reported.current === jobId) return;

    reported.current = jobId;

    // ⛔ `unknown` (the state could not be read, `Q-156`) deliberately without a toast:
    // the cause is a missing right to read the job, not an export failure, and showing
    // an error here would blame the export for something it did not do.
    /*
     * ⛔ `U-25`: the result is a TOAST with a link, not an element in the button
     * row. The «Download the workbook» link inserted into the row next to the
     * button had a different size and look and overflowed the row: «Delete
     * document» moved to a second row under the period field — the most dangerous
     * document action ended up where nobody expects it. The toast takes no
     * space in the row at all, so the export state does not affect the layout.
     *
     * ⚠ `autoClose: false`: the file is fetched when the person returns to the
     * tab, not within four seconds. A closed toast does not lose the file —
     * the same link remains in «My jobs» (`JobFacts.JobResultLink`).
     *
     * ⚠ The address is the same as it was (`a[href^="/api/v1/documents/{id}/export/"]`),
     * — `e2e/zz-walkthrough.spec.ts` relies on it; the toast is rendered in
     * the same document.
     */
    if (outcome === 'succeeded' && !inFlow) {
      if (exportKey.length > 0) {
        notifications.show({
          id: `export-ready-${jobId}`,
          color: 'statusSuccess',
          autoClose: false,
          closeButtonProps: notificationCloseButtonProps,
          message: (
            <Anchor
              size="sm"
              href={`/api/v1/documents/${started.documentId}/export/${encodeURIComponent(exportKey)}`}
              download
            >
              {exportReadyLabel(started.format)}
            </Anchor>
          ),
        });
      }
    }

    if (outcome === 'failed') {
      // ⛔ `X-04`: the reason comes from the catalogue BY CODE, not from `error`. `error` is
      // the server's `ex.Message` (`FinishAsync(..., errorMessage: ex.Message)`):
      // a developer's Ukrainian sentence or DB text, and in the toast of an English
      // screen it was the only thing the person saw. `message` is even less suitable
      // — it is the last progress, stale on failure.
      notifications.show({
        color: 'statusError',
        message: errorCodeText(job.data?.errorCode, t('document.exportFailed')),
        closeButtonProps: notificationCloseButtonProps,
      });
    }
  }, [jobId, outcome, job.data?.errorCode, exportKey, inFlow, started.documentId, started.format]);

  const startIn = (target: ExportFormat): void => {
    if (running) return;
    setFormat(target);
    settled.run(() => start.mutateAsync({ documentId, periodKey, format: target }), { readOnly: true });
  };

  useEffect(() => {
    if (startRef === undefined) return undefined;
    startRef.current = startIn;

    return () => {
      if (startRef.current === startIn) startRef.current = null;
    };
  });

  if (!withTrigger) {
    // ⚠ `role="status"`: the build runs in the background, the screen reader must hear that it is in progress.
    if (!running && outcome === 'succeeded' && inFlow && exportKey.length > 0 && closed !== jobId) {
      return (
        <ReadyFile
          href={`/api/v1/documents/${String(documentId)}/export/${encodeURIComponent(exportKey)}`}
          label={exportReadyLabel(started.format)}
          onClose={() => setClosed(jobId)}
        />
      );
    }

    return running ? (
      <Group gap="xs" wrap="nowrap" role="status" data-testid="export-running-label" data-export-state="running">
        <Loader size={12} />
        <Text size="xs" c="dimmed">
          {t('document.exportBuilding')}
        </Text>
      </Group>
    ) : null;
  }

  return (
    /*
     * ⛔ `U-15`: export is ONE unit, visibly separated from import.
     * Previously the row read «Validate · Import from Excel · Excel CSV JSON ·
     * Export»: the format switch stood right after the import, without a label, and
     * read as an import setting although it controls the export. Now the
     * «Export» button comes FIRST, the format right after it, both in a shared group with
     * `role="group"` behind a vertical divider: next to «Import from
     * Excel» there is now a border and the word «Export», not a bare list of formats.
     * No new text was added — the divider and the order
     * explain the grouping, and the row width does not grow.
     */
    <Group gap="xs" wrap="nowrap" role="group" aria-label={t('document.export')} data-testid="export-unit">
      {/* ⚠ The divider is the first element of the unit itself, not of the page: this way it
          stands even where there is no import (operator without `Document.Import`), and
          separates the export from what comes before it. */}
      <Divider orientation="vertical" />

      {/*
       * ⛔ `U-25`: the button in progress does NOT change width and does not lose its label.
       * Mantine's `loading` hid the label leaving only the spinner, and changing the text
       * «Export» → «Building...» changed the width — and the document heading
       * jumped to a separate row.
       *
       * ✎ 2026-10-06 (the person's screenshot: «the export button looks bigger»):
       * previously both labels lay in one grid cell, so the button width
       * AT REST equalled the longer of them — «Building...» (Russian
       * «Формирование...»), and «Export» stood amid empty fields, wider
       * than its neighbours. Now the visible label is ONE and the same in both states, and
       * the work is shown by a strip at the bottom of the button (`exportButton.css`) and the text
       * «Building...» for the screen reader — the width equals the neighbours and does not jump.
       */}
      <Button
        variant="default"
        disabled={running}
        aria-busy={running}
        data-export-state={running ? 'running' : 'idle'}
        className="ecr-export-button"
        onClick={() => settled.run(() => start.mutateAsync({ documentId, periodKey, format }), { readOnly: true })}
      >
        {t('document.export')}
        <VisuallyHidden aria-hidden={!running} data-testid="export-running-label">
          {running ? t('document.exportBuilding') : ''}
        </VisuallyHidden>
      </Button>

      <SegmentedControl
        aria-label={t('document.exportFormat')}
        value={format}
        onChange={(value) => setFormat(value as ExportFormat)}
        disabled={running}
        data={exportFormatOptions()}
      />
    </Group>
  );
}
