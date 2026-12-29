import { useMemo, useState, type JSX } from 'react';
import { Accordion, Button, Group, Stack, Text, TextInput, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { statusKey } from '@/shared/ui/StatusBadge';
import { sheetCodeLabel, sheetDisplayName } from './sheetDisplay';
import {
  archiveDocumentSheetsKey,
  fetchArchiveDocumentSheets,
  type ArchivePendingDocument,
  type ArchivePendingSheet,
} from './archiveReadinessApi';

/** From this number of documents above the groups — search by document number. */
const FindFrom = 8;

/** What is waived: the sheet on the first returned month and the months to choose from (sheet, document; rejected among them). */
export interface WaiveTarget {
  readonly sheet: ArchivePendingSheet;
  readonly sheetMonths: readonly number[];
  readonly documentMonths: readonly number[];
  readonly rejectedMonths: readonly number[];
}

/** A period of the list; rejected — with the same state word as the sheet badge. */
function monthText(periodKey: number, rejected: readonly number[], kind: string | undefined): string {
  const name = periodNameOf(periodKey, kind);
  return rejected.includes(periodKey) ? `${name} (${t(statusKey('sheet', 'Rejected'))})` : name;
}

/** Sheets of the open group: a separate document request (review #1257), mounted only by the open group. */
function DocumentSheets({
  projectId,
  periodKind,
  document,
  canWaive,
  onWaive,
}: {
  readonly projectId: number;
  /** `PeriodKind` of the project. */
  readonly periodKind: string | undefined;
  readonly document: ArchivePendingDocument;
  readonly canWaive: boolean;
  readonly onWaive: (target: WaiveTarget) => void;
}): JSX.Element {
  const sheets = useQuery({
    queryKey: archiveDocumentSheetsKey(projectId, document.documentId),
    queryFn: () => fetchArchiveDocumentSheets(projectId, document.documentId),
    retry: false,
  });
  if (sheets.isPending) {
    return (
      <Text size="sm" c="dimmed" data-archive-sheets="loading">
        {t('projects.archiveReadiness.loading')}
      </Text>
    );
  }
  if (sheets.data === undefined) {
    return (
      <Text size="sm" c="statusWarning" data-archive-sheets="failed">
        {t('projects.archiveReadiness.sheetsFailed')}
      </Text>
    );
  }
  const documentMonths = [...new Set(sheets.data.sheets.flatMap((s) => s.periodKeys))].sort((a, b) => a - b);
  return (
    <Stack gap="xs" data-archive-sheets="">
      {sheets.data.sheets.map((sheet) => (
        <Group
          key={sheet.documentSheetId}
          justify="space-between"
          wrap="nowrap"
          gap="sm"
          data-testid="archive-returned-sheet"
          data-months={sheet.periodKeys.join(',')}
          data-rejected-months={sheet.rejectedPeriodKeys.join(',')}
        >
          <Stack gap="xs" style={{ minWidth: 0 }}>
            <Text size="sm" title={sheetCodeLabel(sheet)}>
                {sheetDisplayName(sheet)}
              </Text>
            <Text size="xs" c="dimmed">
              {sheet.periodKeys.map((key) => monthText(key, sheet.rejectedPeriodKeys, periodKind)).join(', ')}
            </Text>
          </Stack>
          {canWaive && (
            <Button
              size="xs"
              variant="default"
              style={{ flexShrink: 0 }}
              data-waive-document-sheet={String(sheet.documentSheetId)}
              onClick={() => {
                const first = sheet.periodKeys[0] ?? 0;
                onWaive({
                  sheet: {
                    documentId: document.documentId,
                    documentName: document.documentName,
                    documentSheetId: sheet.documentSheetId,
                    sheetCode: sheet.sheetCode,
                    sheetName: sheet.sheetName,
                    copyOrdinal: sheet.copyOrdinal,
                    periodKey: first,
                    status: sheet.rejectedPeriodKeys.includes(first) ? 'Rejected' : 'Draft',
                  },
                  sheetMonths: sheet.periodKeys,
                  documentMonths,
                  rejectedMonths: sheet.rejectedPeriodKeys,
                });
              }}
            >
              {t('projects.archiveReadiness.waive')}
            </Button>
          )}
        </Group>
      ))}
    </Stack>
  );
}

/**
 * ✎ fx-lifecycle-not-submitted-grouped (tester b75 MED-3: "Not submitted" — ~330 flat "sheet×month" rows, truncated to the first
 * 200; one's own document could not be found): returned for rework — a row per EACH project document (a counter and returned ones, collapsed), inside —
 * sheets with a list of months (returned ones marked) and the "not submitted" action. The group's sheets arrive as a separate request when the group
 * is opened (review #1257): 200 documents — 200 rows and no sheets until the group is opened.
 */
export function ReturnedByDocument({
  projectId,
  periodKind,
  documents,
  canWaive,
  onWaive,
}: {
  readonly projectId: number;
  /** `PeriodKind` of the project. */
  readonly periodKind: string | undefined;
  readonly documents: readonly ArchivePendingDocument[];
  readonly canWaive: boolean;
  readonly onWaive: (target: WaiveTarget) => void;
}): JSX.Element {
  const [find, setFind] = useState('');
  const [open, setOpen] = useState<string[]>(() => (documents.length === 1 && documents[0] !== undefined ? [String(documents[0].documentId)] : []));
  const shown = useMemo(() => {
    const needle = find.trim().toLowerCase();
    return needle === '' ? documents : documents.filter((d) => d.documentName.toLowerCase().includes(needle));
  }, [documents, find]);

  return (
    <Stack gap="xs" data-archive-returned="">
      <Title order={5}>{t('projects.archiveReadiness.returned')}</Title>
      {documents.length >= FindFrom && (
        <TextInput
          label={t('projects.archiveReadiness.findDocument')}
          value={find}
          onChange={(event) => setFind(event.currentTarget.value)}
          maw={320}
          data-archive-find=""
        />
      )}
      {shown.length === 0 ? (
        <Text size="sm" c="dimmed">
          {t('projects.archiveReadiness.noMatch')}
        </Text>
      ) : (
        <Accordion multiple variant="contained" chevronPosition="left" value={open} onChange={setOpen}>
          {shown.map((document) => {
            const value = String(document.documentId);
            return (
              <Accordion.Item key={value} value={value} data-testid="archive-returned-document" data-document-id={value}>
                <Accordion.Control>
                  <Group gap="sm" wrap="nowrap">
                    <Text size="sm" ff="monospace" fw={500}>
                      {document.documentName}
                    </Text>
                    <Text size="sm" c="dimmed">
                      {t('projects.archiveReadiness.docCount', { count: document.count })}
                    </Text>
                    {document.rejectedCount > 0 && (
                      <Text size="sm" c="statusWarning" data-archive-rejected={String(document.rejectedCount)}>
                        {t('projects.archiveReadiness.docRejected', { count: document.rejectedCount })}
                      </Text>
                    )}
                  </Group>
                </Accordion.Control>
                <Accordion.Panel>
                  {open.includes(value) && (
                    <DocumentSheets projectId={projectId} periodKind={periodKind} document={document} canWaive={canWaive} onWaive={onWaive} />
                  )}
                </Accordion.Panel>
              </Accordion.Item>
            );
          })}
        </Accordion>
      )}
    </Stack>
  );
}
