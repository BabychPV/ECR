import { useState, type JSX } from 'react';
import { Button, VisuallyHidden } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
// ⛔ D-132: the dialog is loaded on first open, not together with the document page (chunk budget).
import { LazyConfirmModal } from '@/features/workflow/lazyDialogs';
import { publishFocus, useFocusedCell } from './focusStore';
import { isDeletableRow, useDeleteRow } from './useDeleteRow';
import { rowKeyText } from './rowKeyText';

interface DeleteRowControlProps {
  readonly documentId: number;
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly slice: TableSliceDto;
  /** All rows of the document table (without a filter/sort view): "Row N" is the document number. Not set — the grid position. */
  readonly documentRows?: readonly { readonly rowKey: string }[] | undefined;

  /** The row was deleted on the server — the slice must be re-read. */
  readonly onDeleted: () => void;
}

/**
 * Human label of a row for the dialog: the caption, otherwise the key; a service GUID — "Row N", as in the grid (position — the on-screen number,
 * 1-based). ✎ fx-doc-workflow-ux AC-4 (A-12): previously "row #0" by the server's sequence number, while the grid showed "Row 2".
 */
function rowLabel(row: { readonly label?: string | null | undefined; readonly rowKey: string }, position: number): string {
  if (row.label !== undefined && row.label !== null && row.label !== '') return row.label;

  return rowKeyText(row.rowKey, position);
}

/**
 * "Delete row" of a dynamic table (`D3-A`): acts on the row of the focused cell, confirmation — the mockup's `ConfirmDialog`
 * (`KIT.md` §6.9: object name in the title, consequences, verb on the button, focus on "Cancel").
 *
 * ⛔ The button is disabled until the grid has focus on a user-added row (the server would reject a template
 * row anyway). We do not ask for a reason for deletion: decision D3-A — confirmation only.
 */
export function DeleteRowControl(props: DeleteRowControlProps): JSX.Element {
  const { documentId, tableInstanceId, periodKey, slice, documentRows, onDeleted } = props;

  const focus = useFocusedCell(tableInstanceId, periodKey);
  const row = focus === null ? undefined : slice.rows[focus.rowIndex];
  const deletable = isDeletableRow(row);
  const hintId = `delete-row-hint-${String(tableInstanceId)}`;

  const [target, setTarget] = useState<{ readonly rowKey: string; readonly label: string } | null>(null);

  const remove = useDeleteRow(documentId, tableInstanceId, periodKey, () => {
    // Focus was on the deleted row; after the re-read a neighbouring one would end up there.
    publishFocus(tableInstanceId, periodKey, null);
    onDeleted();
  });

  return (
    <>
      <Button
        variant="default"
        disabled={!deletable}
        // ⚠ The explanation is not just `title` (it is invisible from the keyboard and to screen readers): hidden text via `aria-describedby`.
        {...(deletable ? {} : { title: t('grid.deleteRowHint'), 'aria-describedby': hintId })}
        onClick={() => {
          if (row === undefined || !deletable) return;
          const documentIndex = documentRows?.findIndex((candidate) => candidate.rowKey === row.rowKey) ?? -1;
          setTarget({ rowKey: row.rowKey, label: rowLabel(row, (documentIndex >= 0 ? documentIndex : (focus?.rowIndex ?? 0)) + 1) });
        }}
      >
        {t('grid.deleteRow')}
      </Button>
      {!deletable && <VisuallyHidden id={hintId}>{t('grid.deleteRowHint')}</VisuallyHidden>}

      <LazyConfirmModal
        opened={target !== null}
        title={t('grid.deleteRowTitle', { row: target?.label ?? '' })}
        consequences={[t('grid.deleteRowConsequence'), { text: t('grid.deleteRowNote'), note: true }]}
        verb={t('grid.deleteRowVerb')}
        isPending={remove.isPending}
        onConfirm={() => {
          if (target === null || remove.isPending) return;
          remove.mutate({ rowKey: target.rowKey, shownVersion: slice.templateVersionId }, { onSettled: () => setTarget(null) });
        }}
        onClose={() => {
          if (!remove.isPending) setTarget(null);
        }}
      />
    </>
  );
}
