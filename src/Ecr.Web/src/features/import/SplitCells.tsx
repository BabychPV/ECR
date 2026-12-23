import type { JSX } from 'react';
import { Alert, Button, Checkbox, Stack, Table, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import type { ImportSplitCell } from '@/api/types';
import { requestCellSplit } from '@/features/permits/history/splitRequest';
import { dayMonth, dottedDate } from '@/features/permits/history/splitModel';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { notificationCloseButtonProps } from '@/shared/ui/notify';

/** The document and the period the workbook was imported into. */
export interface SplitScope {
  readonly documentId: number;
  readonly periodKey: number;
}

/** How many cells the message after the import renders as buttons; the rest is a number (the preview lists all of them). */
const LeftListLimit = 50;

/** One message of this kind: a new import replaces the list of the previous one. */
const LeftMessageId = 'import-split-left';

export function splitKey(cell: ImportSplitCell): string {
  return `${String(cell.tableInstanceId ?? '')}:${cell.tableCode ?? ''}:${cell.rowKey}:${cell.columnCode}`;
}

function placeOf(cell: ImportSplitCell): string {
  const table = localized(cell.tableNameL10n);
  const sheet = localized(cell.sheetNameL10n);
  const column = localized(cell.columnNameL10n);

  // A row that people added has a long code instead of a name, so the address in the file tells more.
  const row = typeof cell.excelCell === 'string' ? `${t('import.excelCell')} ${cell.excelCell}` : cell.rowKey;

  return [sheet, table !== '' ? table : (cell.tableCode ?? ''), column !== '' ? column : cell.columnCode, row].filter((part) => part !== '').join(' · ');
}

function openSplit(cell: ImportSplitCell, scope: SplitScope): void {
  requestCellSplit({
    ...scope,
    tableInstanceId: Number(cell.tableInstanceId),
    tableDefId: cell.tableDefId,
    sheetCopyId: cell.sheetCopyId ?? null,
    rowKey: cell.rowKey,
    columnCode: cell.columnCode,
  });
}

export interface SplitCellsAlertProps {
  readonly cells: readonly ImportSplitCell[];
  /** Keys of the cells the person marked: their parts go. */
  readonly marked: ReadonlySet<string>;
  readonly onMark: (key: string, checked: boolean) => void;
  readonly show: (value: unknown) => string;
  /** Closes the preview for the split window; `null` — there is still something to apply, the window is offered after that. */
  readonly onOpen: (() => void) | null;
  readonly scope: SplitScope;
}

/** fx-import-split-month: the cells of the workbook that fall on a value divided between permits. */
export function SplitCellsAlert({ cells, marked, onMark, show, onOpen, scope }: SplitCellsAlertProps): JSX.Element {
  const left = cells.filter((cell) => !marked.has(splitKey(cell))).length;

  return (
    <Alert color="statusWarning" title={t('import.splitTitle', { count: left })} data-testid="import-split-cells">
      <Stack gap="xs">
        <Text size="sm">{t('import.splitHint')}</Text>
        <Table withTableBorder aria-label={t('import.splitTitle', { count: left })}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('import.table')}</Table.Th>
              <Table.Th>{t('import.splitParts')}</Table.Th>
              <Table.Th>{t('import.mine')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {cells.map((cell) => {
              const key = splitKey(cell);

              return (
                <Table.Tr key={key}>
                  <Table.Td>{placeOf(cell)}</Table.Td>
                  <Table.Td>
                    {cell.partsHidden && <Text size="sm">{t('import.splitHidden')}</Text>}
                    {cell.parts.map((part) => (
                      <Text key={part.partNo} size="sm">
                        {`${part.permit ?? '—'} · ${dayMonth(part.dayFrom)}–${dottedDate(part.dayTo)}: ${
                          part.value === null || part.value === undefined ? t('import.splitNoValue') : show(part.value)
                        }`}
                      </Text>
                    ))}
                  </Table.Td>
                  <Table.Td>
                    {cell.canReplace ? (
                      <Checkbox
                        checked={marked.has(key)}
                        onChange={(event) => onMark(key, event.currentTarget.checked)}
                        label={t('import.splitReplace')}
                        aria-label={`${t('import.splitReplace')} — ${placeOf(cell)}`}
                      />
                    ) : (
                      <>
                        <Text size="sm">{show(cell.newValue)}</Text>
                        {!cell.partsHidden && <Text size="xs" c="dimmed">{t('import.splitOneNumber')}</Text>}
                        {onOpen !== null && !cell.partsHidden && (
                          <Button
                            size="xs"
                            variant="subtle"
                            aria-label={`${t('import.splitOpen')} — ${placeOf(cell)}`}
                            onClick={() => {
                              onOpen();
                              openSplit(cell, scope);
                            }}
                          >
                            {t('import.splitOpen')}
                          </Button>
                        )}
                      </>
                    )}
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      </Stack>
    </Alert>
  );
}

/** Forgets the list of the previous import: its cells may have been written since. */
export function hideSplitLeft(): void {
  notifications.hide(LeftMessageId);
}

/** The message after the import: which cells of the workbook were NOT written, each with the split window. It stays until closed. */
export function showSplitLeft(cells: readonly ImportSplitCell[], scope: SplitScope): void {
  notifications.show({
    id: LeftMessageId,
    color: 'statusWarning',
    title: t('import.splitLeftTitle', { count: cells.length }),
    message: (
      <Stack gap="xs">
        <Text size="sm">{t('import.splitLeftHint')}</Text>
        <Stack gap="xs" align="flex-start" mah="40vh" style={{ overflowY: 'auto' }} data-testid="import-split-left">
          {cells.slice(0, LeftListLimit).map((cell) =>
            cell.partsHidden ? (
              <Text key={splitKey(cell)} size="xs">{`${placeOf(cell)}. ${t('import.splitHidden')}`}</Text>
            ) : (
              <Button key={splitKey(cell)} size="xs" variant="subtle" onClick={() => openSplit(cell, scope)}>
                {placeOf(cell)}
              </Button>
            ),
          )}
        </Stack>
        {cells.length > LeftListLimit && (
          <Text size="xs">{t('import.splitLeftMore', { count: cells.length - LeftListLimit })}</Text>
        )}
      </Stack>
    ),
    autoClose: false,
    closeButtonProps: notificationCloseButtonProps,
  });
}
