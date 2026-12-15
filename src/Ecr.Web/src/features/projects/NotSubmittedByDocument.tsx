import { useMemo, useState, type JSX } from 'react';
import { Accordion, Button, Group, Stack, Text, TextInput, Title } from '@mantine/core';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import type { ArchivePendingDocument, ArchivePendingDocumentSheet, ArchivePendingSheet } from './archiveReadinessApi';

/** Від цієї кількості документів над групами — пошук за номером документа. */
const FindFrom = 8;

function sheetLabel(sheet: Pick<ArchivePendingDocumentSheet, 'sheetCode' | 'copyOrdinal'>): string {
  return sheet.copyOrdinal > 1 ? `${sheet.sheetCode} #${String(sheet.copyOrdinal)}` : sheet.sheetCode;
}

function month(periodKey: number): string {
  return formatPeriodKey(periodKey) || String(periodKey);
}

/**
 * ✎ fx-lifecycle-not-submitted-grouped (тестер b75 MED-3: «Not submitted» — ~330 плоских рядків «аркуш×місяць», обрізаних першими
 * 200; свого документа не знайти): не подане — група на КОЖЕН документ проєкту (рядок із лічильником, згорнутий), усередині —
 * аркуші з переліком місяців і дія «не подається». Вміст групи монтується лише відкритим (200 документів — 200 рядків, не тисячі).
 */
export function NotSubmittedByDocument({
  documents,
  canWaive,
  onWaive,
}: {
  readonly documents: readonly ArchivePendingDocument[];
  readonly canWaive: boolean;
  readonly onWaive: (sheet: ArchivePendingSheet, months: readonly number[]) => void;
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
              <Accordion.Item
                key={value}
                value={value}
                data-testid="archive-not-submitted-document"
                data-document-id={value}
              >
                <Accordion.Control>
                  <Group gap="sm" wrap="nowrap">
                    <Text size="sm" ff="monospace" fw={500}>
                      {document.documentName}
                    </Text>
                    <Text size="sm" c="dimmed">
                      {t('projects.archiveReadiness.docCount', { count: document.count })}
                    </Text>
                  </Group>
                </Accordion.Control>
                <Accordion.Panel>
                  {open.includes(value) && (
                    <Stack gap="xs">
                      {document.sheets.map((sheet) => (
                        <Group
                          key={sheet.documentSheetId}
                          justify="space-between"
                          wrap="nowrap"
                          gap="sm"
                          data-testid="archive-not-submitted-sheet"
                          data-months={sheet.periodKeys.join(',')}
                        >
                          <Stack gap="xs" style={{ minWidth: 0 }}>
                            <Text size="sm">{`${sheetLabel(sheet)} · ${localized(sheet.sheetName)}`}</Text>
                            <Text size="xs" c="dimmed">
                              {sheet.periodKeys.map(month).join(', ')}
                            </Text>
                          </Stack>
                          {canWaive && (
                            <Button
                              size="xs"
                              variant="default"
                              style={{ flexShrink: 0 }}
                              data-waive-document-sheet={String(sheet.documentSheetId)}
                              onClick={() =>
                                onWaive(
                                  {
                                    documentId: document.documentId,
                                    documentName: document.documentName,
                                    documentSheetId: sheet.documentSheetId,
                                    sheetCode: sheet.sheetCode,
                                    sheetName: sheet.sheetName,
                                    copyOrdinal: sheet.copyOrdinal,
                                    periodKey: sheet.periodKeys[0] ?? 0,
                                    status: 'NotSubmitted',
                                  },
                                  sheet.periodKeys,
                                )
                              }
                            >
                              {t('projects.archiveReadiness.waive')}
                            </Button>
                          )}
                        </Group>
                      ))}
                    </Stack>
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
