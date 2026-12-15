import { useMemo, useState, type JSX } from 'react';
import { Accordion, Button, Group, Stack, Text, TextInput, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { statusKey } from '@/shared/ui/StatusBadge';
import {
  archiveDocumentSheetsKey,
  fetchArchiveDocumentSheets,
  type ArchivePendingDocument,
  type ArchivePendingDocumentSheet,
  type ArchivePendingSheet,
} from './archiveReadinessApi';

/** Від цієї кількості документів над групами — пошук за номером документа. */
const FindFrom = 8;

/** Що знімається: аркуш на першому не поданому місяці й місяці для вибору (аркуша, документа; відхилені з них). */
export interface WaiveTarget {
  readonly sheet: ArchivePendingSheet;
  readonly sheetMonths: readonly number[];
  readonly documentMonths: readonly number[];
  readonly rejectedMonths: readonly number[];
}

function sheetLabel(sheet: Pick<ArchivePendingDocumentSheet, 'sheetCode' | 'copyOrdinal'>): string {
  return sheet.copyOrdinal > 1 ? `${sheet.sheetCode} #${String(sheet.copyOrdinal)}` : sheet.sheetCode;
}

/** «Код · назва»; аркуш без назви (у каталозі порожньо) — лише код, без висячого «·» (знімок e2e bc9eab07f). */
function sheetTitle(sheet: ArchivePendingDocumentSheet): string {
  const name = localized(sheet.sheetName).trim();
  return name === '' ? sheetLabel(sheet) : `${sheetLabel(sheet)} · ${name}`;
}

function month(periodKey: number): string {
  return formatPeriodKey(periodKey) || String(periodKey);
}

/** Місяць переліку; відхилений — з тим самим словом стану, що й бейдж аркуша. */
function monthText(periodKey: number, rejected: readonly number[]): string {
  return rejected.includes(periodKey) ? `${month(periodKey)} (${t(statusKey('sheet', 'Rejected'))})` : month(periodKey);
}

/** Аркуші відкритої групи: окремий запит документа (огляд #1257), монтується лише відкритою групою. */
function DocumentSheets({
  projectId,
  document,
  canWaive,
  onWaive,
}: {
  readonly projectId: number;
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
          data-testid="archive-not-submitted-sheet"
          data-months={sheet.periodKeys.join(',')}
          data-rejected-months={sheet.rejectedPeriodKeys.join(',')}
        >
          <Stack gap="xs" style={{ minWidth: 0 }}>
            <Text size="sm">{sheetTitle(sheet)}</Text>
            <Text size="xs" c="dimmed">
              {sheet.periodKeys.map((key) => monthText(key, sheet.rejectedPeriodKeys)).join(', ')}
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
                    status: sheet.rejectedPeriodKeys.includes(first) ? 'Rejected' : 'NotSubmitted',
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
 * ✎ fx-lifecycle-not-submitted-grouped (тестер b75 MED-3: «Not submitted» — ~330 плоских рядків «аркуш×місяць», обрізаних першими
 * 200; свого документа не знайти): не подане — рядок на КОЖЕН документ проєкту (лічильник і повернені, згорнутий), усередині —
 * аркуші з переліком місяців (повернені позначено) і дія «не подається». Аркуші групи приходять окремим запитом, коли групу
 * відкрито (огляд #1257): 200 документів — 200 рядків і жодного аркуша, доки групу не відкрито.
 */
export function NotSubmittedByDocument({
  projectId,
  documents,
  canWaive,
  onWaive,
}: {
  readonly projectId: number;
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
    <Stack gap="xs" data-archive-not-submitted="">
      <Title order={5}>{t('projects.archiveReadiness.notSubmitted')}</Title>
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
              <Accordion.Item key={value} value={value} data-testid="archive-not-submitted-document" data-document-id={value}>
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
                    <DocumentSheets projectId={projectId} document={document} canWaive={canWaive} onWaive={onWaive} />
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
