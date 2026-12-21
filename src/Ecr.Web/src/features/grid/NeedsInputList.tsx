import type { JSX } from 'react';
import { Anchor, List, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { requestCellNavigation } from './cellNavigation';
import { needsInputHint, type NeedsInputCell } from './needsInput';

/** How many list items in the popup (the rest — "…", F8 leads to them). */
const ListLimit = 50;

/** List of unfilled required cells in the `NeedsInputCounter` popup — a link to the cell. */
export default function NeedsInputList({
  cells,
  tableDefId,
  tableInstanceId,
  columnHeader,
  rowLabel,
  unmountedTables,
}: {
  readonly cells: readonly NeedsInputCell[];
  readonly tableDefId: number | undefined;
  readonly tableInstanceId: number;
  readonly columnHeader: (code: string) => string;
  readonly rowLabel: (rowKey: string) => string;
  readonly unmountedTables: number;
}): JSX.Element {
  return (
    <>
      <List size="sm" data-needs-input-list="">
        {cells.slice(0, ListLimit).map((cell) => (
          <List.Item key={`${cell.rowKey}:${cell.columnCode}`}>
            <Anchor
              component="button"
              type="button"
              size="sm"
              data-needs-input-link={`${cell.rowKey}:${cell.columnCode}`}
              onClick={() => {
                if (tableDefId === undefined) return;
                requestCellNavigation({ tableDefId, tableInstanceId, rowKey: cell.rowKey, columnCode: cell.columnCode });
              }}
            >
              {`${columnHeader(cell.columnCode)} · ${rowLabel(cell.rowKey)}`}
            </Anchor>
            <Text span size="sm" c="dimmed">{` — ${needsInputHint(cell)}`}</Text>
          </List.Item>
        ))}
      </List>
      {cells.length > ListLimit && <Text size="sm">…</Text>}
      {/* ✎ DOCUX L9: tables not yet opened by scrolling are named directly, not silently "all". */}
      {unmountedTables > 0 && (
        <Text size="xs" c="dimmed" mt="xs" data-needs-input-unmounted={unmountedTables}>
          {t('grid.needsInput.otherTables', { count: unmountedTables })}
        </Text>
      )}
    </>
  );
}
