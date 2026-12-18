import type { JSX } from 'react';
import { Anchor, List, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { requestCellNavigation } from './cellNavigation';
import { needsInputHint, type NeedsInputCell } from './needsInput';

/** Скільки пунктів переліку в спливаючому вікні (решта — «…», до них веде F8). */
const ListLimit = 50;

/** Перелік незаповнених обов'язкових комірок у спливаючому вікні `NeedsInputCounter` — посилання до комірки. */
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
      {/* ✎ DOCUX L9: таблиці, ще не відкриті прокруткою, — названо прямо, а не мовчки «усе». */}
      {unmountedTables > 0 && (
        <Text size="xs" c="dimmed" mt="xs" data-needs-input-unmounted={unmountedTables}>
          {t('grid.needsInput.otherTables', { count: unmountedTables })}
        </Text>
      )}
    </>
  );
}
