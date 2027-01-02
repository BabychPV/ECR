import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { useState, type JSX } from 'react';
import { Alert, Anchor, Badge, Button, Group, List, Stack, Text } from '@mantine/core';
import type { DocumentTableDto } from '@/api/types';
import { formatCount } from '@/shared/format/plural';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { HeaderSplitDialog, lineKey, useLineSlices } from './HeaderSplitDialog';
import { firstLinePerRow, headerSplitLinesOf, orderedLines, pendingRowsByTable, type HeaderSplitLine } from './headerSplitModel';

/** Rows shown while the banner is collapsed. */
const CollapsedRows = 3;
import { rowDisplayName } from './rowName';
import { dayMonth, dottedDate, splitUnitLabel } from './splitModel';
import { usePermitHistory } from './usePermitHistory';

export interface HeaderSplitBannerProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** The page's tables of the period (table instances: their names and ids for the save). */
  readonly tables: readonly DocumentTableDto[] | undefined;
  readonly readOnly: boolean;
  /** «Show rows»: a listed row goes to its cell in the grid. */
  readonly onReveal?: ((tableInstanceId: number, rowKey: string) => void) | undefined;
}

/**
 * Feature (j) Ship 2, jh2 (mockup light-1335-jh2): after a mid-month HEADER permit change — «February 2026 must be split in
 * 7 rows (header permit changed on 15.02.2026)», the old → new permit, the rows to split by table, «Show rows» and
 * «Split all…» (jh3). Rows with their own permit column are not affected. Nothing to split — no banner.
 */
export function HeaderSplitBanner({ documentId, periodKey, tables, readOnly, onReveal }: HeaderSplitBannerProps): JSX.Element | null {
  const history = usePermitHistory(documentId, periodKey);
  const found = headerSplitLinesOf(history.data, tables);
  // F13 p223 (3): «Split all» lists the rows still to split when it opens — the same rows the banner counts.
  const [splitting, setSplitting] = useState<readonly HeaderSplitLine[] | null>(null);
  // An open dialog keeps its tables' slices (row names) after the last save leaves nothing to split.
  const slices = useLineSlices(documentId, periodKey, found.some((line) => line.needsSplit) ? found : (splitting ?? []));
  const lines = orderedLines(found, tables, slices);
  const pending = lines.filter((line) => line.needsSplit);
  // F13 p223 (2): compact by default (fg6 «≤ ~2 lines»): the summary, the first rows and «Show all N»; chips when expanded.
  const [expanded, setExpanded] = useState(false);

  const first = pending[0];
  // ⛔ One place in the tree for the dialog, with or without rows left to split: the save response empties the list while the
  // dialog is still open, and a dialog rendered at another place is remounted — it loses what was typed and the
  // mutate(…, { onSuccess: onClose }) callback, so it never closes (e2e permitHeaderSplit jh3, run 50705627509).
  const dialog =
    splitting === null ? null : (
      <HeaderSplitDialog documentId={documentId} periodKey={periodKey} lines={splitting} current={found} slices={slices} onClose={() => setSplitting(null)} />
    );
  if (first === undefined) return splitting === null ? null : <>{null}{dialog}</>;

  const monthLabel = splitUnitLabel(first.month);
  const [before, after] = first.month.parts;
  const pendingRows = firstLinePerRow(pending);
  const rowCount = pendingRows.length;
  const shownRows = expanded ? pendingRows : pendingRows.slice(0, CollapsedRows);
  const byTable = pendingRowsByTable(lines);
  const tableName = (table: DocumentTableDto | null, code: string): string =>
    table === null ? code : localized(table.tableNameL10n) || table.tableCode;

  return (
    <>
      {pending.length > 0 && (
        // ✎ DOCUX L7 (priority 6, after the news of another person's change, F444): "row split needed" — in the message line; the row list — in Status.
        <NoticeSlot
          id="header-split"
          priority={6}
          tone="warning"
          text={t('permits.header.bannerSplitTitle', {
            month: monthLabel,
            rowCount: formatCount(rowCount, 'permits.headerRows'),
            date: after === undefined ? '' : dottedDate(after.dayFrom),
          })}
          actions={readOnly ? [] : [{ label: t('permits.header.splitAll'), run: () => setSplitting(pending) }]}
          testId="notice-header-split"
        >
        <Alert
          color="statusWarning"
          variant="light"
          data-header-split-banner=""
          title={t('permits.header.bannerSplitTitle', {
            month: monthLabel,
            // p3-1110: "1 rows" — the row count in an agreed form (`permits.headerRows.*`).
            rowCount: formatCount(rowCount, 'permits.headerRows'),
            date: after === undefined ? '' : dottedDate(after.dayFrom),
          })}
        >
          <Stack gap="xs">
            <Group justify="space-between" align="flex-start" wrap="wrap" gap="sm">
              <Text size="sm" style={{ flex: '1 1 320px', minWidth: 0 }}>
                {t('permits.header.bannerText', {
                  old: before?.permit ?? '—',
                  until: before === undefined ? '' : dayMonth(before.dayTo),
                  next: after?.permit ?? '—',
                  from: after === undefined ? '' : dayMonth(after.dayFrom),
                })}
              </Text>
              <Group gap="xs">
                {!readOnly && (
                  <Button size="xs" data-header-split-all="" onClick={() => setSplitting(pending)}>
                    {t('permits.header.splitAll')}
                  </Button>
                )}
              </Group>
            </Group>
            {expanded && (
              <Group gap="xs">
                {byTable.map((entry) => (
                  <Badge
                    key={`${String(entry.tableDefId)}#${String(entry.sheetCopyId ?? '')}`}
                    variant="outline"
                    color="statusWarning"
                    tt="none"
                  >
                    {t('permits.header.bannerTableRows', {
                      table: tableName(entry.table, String(entry.tableDefId)),
                      rowCount: formatCount(entry.rows, 'permits.headerRows'),
                    })}
                  </Badge>
                ))}
              </Group>
            )}
            <List size="sm" spacing="xs" data-header-split-rows="">
              {shownRows.map((line) => {
                const slice = slices.get(line.table?.tableInstanceId ?? 0);
                const name = `${tableName(line.table, line.row.tableCode)} — ${rowDisplayName(slice, line.row.rowKey, line.row.permits[0]?.permit)}`;

                return (
                  <List.Item key={lineKey(line)}>
                    {onReveal === undefined || line.table === null ? (
                      name
                    ) : (
                      <Anchor
                        component="button"
                        type="button"
                        size="sm"
                        onClick={() => onReveal(line.table?.tableInstanceId ?? 0, line.row.rowKey)}
                      >
                        {name}
                      </Anchor>
                    )}
                  </List.Item>
                );
              })}
            </List>
            {pendingRows.length > CollapsedRows && (
              <Anchor component="button" type="button" size="sm" data-header-split-show="" onClick={() => setExpanded((value) => !value)}>
                {expanded ? t('permits.header.showLess') : t('permits.header.showAll', { count: pendingRows.length })}
              </Anchor>
            )}
          </Stack>
        </Alert>
        </NoticeSlot>
      )}
      {dialog}
    </>
  );
}
