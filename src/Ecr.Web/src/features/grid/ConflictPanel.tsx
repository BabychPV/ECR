import type { JSX, ReactNode } from 'react';
import { Alert, Button, Group, List, Text } from '@mantine/core';
import type { CellConflictDto } from '@/api/types';
import { isHumanOrigin } from '@/features/audit/api';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { ComparedValue, sentenceWithValues } from '@/shared/ui/ComparedValue';
import { conflictValues, type ConflictColumn } from './conflictValue';
import { isOpaqueRowKey } from './rowKeyText';
import { conflictTimeLabel } from './useCellPatch';
import { editsOverTheirs, hasCurrentVersion, type OpenConflict } from './conflictModel';

/** Conflict panel properties. */
interface ConflictPanelProps {
  readonly conflict: OpenConflict;

  /** Row label as the person sees it (`label`, otherwise the key). */
  readonly rowLabel: (rowKey: string) => string;

  /** Row number on screen (1-based) - for a row without a label; unset - "this row". */
  readonly rowOrdinal?: ((rowKey: string) => number | null) | undefined;

  /** Column header; an unknown column - its code. */
  readonly columnHeader: (columnCode: string) => string;

  /** Column of a value, for showing it as the cell does; unset or unknown - the value as it is stored. */
  readonly columnOf?: ((columnCode: string) => ConflictColumn | undefined) | undefined;

  /** Whether a save is in progress - the buttons wait for its end. */
  readonly busy: boolean;

  /** Repeat MY values with the current row version; the rule comes from here, as the chunk of the grid itself is at its limit. */
  readonly onKeepMine: (overTheirs: typeof editsOverTheirs) => void;

  /** Discard my values and show the current ones. */
  readonly onDiscardMine: () => void;
}

/**
 * Version discrepancy: my value versus the current one - and two ways out (`B-09`).
 *
 * ⛔ Until now the panel showed only the OTHER party's value, and there was no way out of the conflict
 * at all: "Retry save" sent the same edit with the same old row version,
 * the server answered `409` again - and so forever. The person saw "someone changed these
 * cells" with no way either to insist on their own or to accept the other's.
 *
 * ⚠ "Overwrite silently" never became an option: "Keep mine" is a deliberate action
 * of a person who has just seen both values side by side. The retry version is given by the
 * server (`conflicts[].currentVersion`), not by the client.
 *
 * ⚠ A row that no longer exists (`columnCode === '*'`, empty version)
 * does not allow insisting: there is nowhere to write. "Discard" remains for it.
 */
export function ConflictPanel({
  conflict,
  rowLabel,
  columnHeader,
  rowOrdinal,
  columnOf,
  busy,
  onKeepMine,
  onDiscardMine,
}: ConflictPanelProps): JSX.Element {
  const canKeep = conflict.conflicts.some(hasCurrentVersion);
  // ✎ doc-flow-ui-polish AC-1: a row without a label (added by the user) has a GUID key - to the person "Row N" (by the on-screen number,
  // if the grid knows it), not 32 hex characters.
  const rowText = (rowKey: string): string => {
    const label = rowLabel(rowKey);

    if (label !== rowKey) return label;
    const ordinal = rowOrdinal?.(rowKey) ?? null;

    // The sentences say «Row {row}» themselves: here only the number, or it reads «Row Row 1».
    return isOpaqueRowKey(rowKey) ? (ordinal === null ? '—' : String(ordinal)) : rowKey;
  };

  return (
    <Alert color="statusWarning" title={t('grid.conflictTitle')} data-testid="grid-conflict">
      <Text size="sm">{t('grid.conflictHint', { count: conflict.conflicts.length })}</Text>

      <List size="sm" my="xs">
        {conflict.conflicts.map((item) => (
          <List.Item key={`${item.rowKey}:${item.columnCode}`} data-conflict-cell={`${item.rowKey}:${item.columnCode}`}>
            {!hasCurrentVersion(item)
              ? t('grid.conflictRowGone', { row: rowText(item.rowKey) })
              : itemText(item, rowText(item.rowKey), columnHeader(item.columnCode), columnOf?.(item.columnCode))}
          </List.Item>
        ))}
      </List>

      {conflict.more > 0 && (
        // ⛔ The rest does not disappear silently: a person who sees a hundred rows of three hundred
        // thinks they see all of them.
        <Text size="sm">{t('grid.conflictMore', { count: conflict.more })}</Text>
      )}

      <Group gap="xs" mt="xs">
        <Button disabled={!canKeep} loading={busy} onClick={() => onKeepMine(editsOverTheirs)} data-testid="grid-conflict-keep">
          {t('grid.conflictKeepMine')}
        </Button>
        <Button variant="default" disabled={busy} onClick={onDiscardMine} data-testid="grid-conflict-discard">
          {t('grid.conflictDiscardMine')}
        </Button>
      </Group>
    </Alert>
  );
}

/**
 * Who made the other edit - in words for a person.
 *
 * ⚠ AN-115: a grid edit and a workbook import (`UserEdit`, `Import`, `ImportOverwrite`) - the name the
 * server gave; recalculation, integration, migration - "System" as a word in the UI language, not the
 * technical `system` from the response. `null` - "unknown": an empty place would read as "nobody".
 */
export function conflictAuthor(conflict: CellConflictDto): string {
  const origin = conflict.theirOrigin;
  if (origin !== null && origin !== undefined && !isHumanOrigin(origin)) return t('audit.systemAuthor');
  return conflict.theirUser ?? t('grid.conflictUnknownUser');
}

function itemText(item: CellConflictDto, row: string, column: string, source: ConflictColumn | undefined): ReactNode {
  if (item.theirParts != null) {
    const parts = item.theirParts.map((part) => (part == null ? '—' : (formatDecimal(part) ?? String(part)))).join(' + ');

    return t('grid.conflictParts', { row, column, parts });
  }

  const [yours, theirs] = conflictValues(item.yourValue, item.theirValue, source);

  return sentenceWithValues(
    ([yoursMark, theirsMark]) =>
      t('grid.conflictItem', {
        row,
        column,
        yours: yoursMark,
        value: theirsMark,
        // ⚠ `null` means "unknown", and it is written as a word: an empty
        // place would read as "nobody".
        user: conflictAuthor(item),
        time: conflictTimeLabel(item.theirChangedAt) ?? t('grid.conflictUnknownTime'),
      }),
    [<ComparedValue key="yours" text={yours} against={theirs} />, <ComparedValue key="theirs" text={theirs} against={yours} />],
  );
}
