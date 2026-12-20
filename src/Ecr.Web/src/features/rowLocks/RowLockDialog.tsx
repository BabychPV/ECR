import { useState, type JSX } from 'react';
import { Button, Group, List, Modal, Stack, Text, Textarea } from '@mantine/core';
// ⚠ The date field is only in this lazy module (`D-132`): `@mantine/dates` and its styles do not ship with the grid.
import { DateOnlyInput } from '@/shared/dates/DateInputWithStyles';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { todayDateOnly } from '@/shared/format/dateOnly';
import { t } from '@/shared/i18n';
import type { RowLockDto } from '@/features/documents/rowLocks/api';
import { existingLockText, lockFormError, lockFormErrorText, lockRequest, MaxNoteLength, type LockForm } from './rowLockForm';
import type { LockTable } from './rowLockModel';
import { useCreateRowLocks } from './useCreateRowLocks';

/** The row being locked: a key for the request and a name for a person (label or «row N», without the technical key). */
export interface LockRowItem {
  readonly rowKey: string;
  readonly label: string;
}

export interface RowLockDialogProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly table: LockTable;
  /** Rows selected in the grid (a range or the row of the focused cell). */
  readonly rows: readonly LockRowItem[];
  /** ✎ fx-live-b87-meds AC-3: current locks among `rows` — the dialog tells about them instead of silently opening. */
  readonly existingLocks?: readonly RowLockDto[];
  readonly onClose: () => void;
  /** Refresh of the lock list and slices after creation (the grid's `useRowLocksRefresh`). */
  readonly refresh: () => Promise<void>;
}

/** How many row names to show individually; the rest — «and N more». */
const ListedRows = 8;

/**
 * ✎ B139 (B75): «Lock rows…» — rows (selected in the grid), dates from–to (end inclusive, the project time
 * zone is computed by the server) and an optional note. A dialog per `KIT.md` §6: the action name in the title, the consequence in words,
 * a verb on the button, «Cancel» next to it.
 *
 * ⚠ «Lock» is disabled until the form passes the `lockFormError` check; the rest (a past date, a row already
 * locked, no right) is told by the server — `showApiError` with the catalog text, the dialog stays open.
 *
 * ⛔ Lazy module (`D-132`): the grid loads it only on first open.
 */
export default function RowLockDialog({ documentId, periodKey, table, rows, existingLocks = [], onClose, refresh }: RowLockDialogProps): JSX.Element {
  const [fromDate, setFromDate] = useState(() => todayDateOnly());
  const [toDate, setToDate] = useState('');
  const [note, setNote] = useState('');

  const form: LockForm = { rowKeys: rows.map((row) => row.rowKey), fromDate, toDate, note };
  const error = lockFormError(form);
  const create = useCreateRowLocks(documentId, onClose, refresh);

  // FR-14.26: the spinner is not immediate (a short request does not flicker).

  const createLoading = usePendingLoading(create.isPending);


  const submit = (): void => {
    if (error !== null || create.isPending) return;
    create.mutate(lockRequest(form, table, periodKey));
  };

  const close = (): void => {
    if (!create.isPending) onClose();
  };

  return (
    <Modal opened onClose={close} title={t('rowLock.dialogTitle', { count: rows.length })} data-row-lock-dialog>
      <Stack gap="sm">
        {/* ✎ fx-live-leftovers AC-2: initial focus is on the text, not on «From»: the date field opens a calendar on focus, and the first Esc closed only it (PA3-U-04), so the dialog «did not close on Esc». */}
        <Text size="sm" data-autofocus tabIndex={-1} style={{ outline: 'none' }}>
          {t('rowLock.dialogBody')}
        </Text>

        {existingLocks.length > 0 && (
          <div data-row-lock-existing>
            <Text size="sm" fw={500}>
              {t('rowLock.listTitle')}
            </Text>
            <List size="sm">
              {existingLocks.map((existing) => (
                <List.Item key={existing.id}>
                  {rows.find((row) => row.rowKey === existing.rowKey)?.label ?? existing.rowKey}: {existingLockText(existing)}
                </List.Item>
              ))}
            </List>
          </div>
        )}

        <div>
          <Text size="sm" fw={500} id="row-lock-rows-label">
            {t('rowLock.rowsLabel', { count: rows.length })}
          </Text>
          <List size="sm" aria-labelledby="row-lock-rows-label" data-row-lock-rows>
            {rows.slice(0, ListedRows).map((row) => (
              <List.Item key={row.rowKey}>{row.label}</List.Item>
            ))}
          </List>
          {rows.length > ListedRows && (
            <Text size="sm" c="dimmed">
              {t('rowLock.rowsMore', { count: rows.length - ListedRows })}
            </Text>
          )}
        </div>

        {/* ✎ fx-live-b88-meds AC-3: «Note» sits ABOVE the dates — the calendar opening downward covered this field. */}
        <Textarea
          label={t('rowLock.noteLabel')}
          autosize
          minRows={2}
          maxRows={5}
          value={note}
          maxLength={MaxNoteLength + 50}
          onChange={(event) => setNote(event.currentTarget.value)}
          data-row-lock-note
        />

        <Group grow align="flex-start">
          <DateOnlyInput label={t('rowLock.fromLabel')} value={fromDate} onChange={setFromDate} clearable={false} />
          <DateOnlyInput label={t('rowLock.toLabel')} value={toDate} onChange={setToDate} />
        </Group>

        {/* The explanation is under the row, not a `description` of one field: otherwise «To» sits lower than «From». An empty «To» is a calm hint, not an error. */}
        <Text size="xs" c="dimmed" data-row-lock-hint={toDate === '' ? 'required' : 'inclusive'}>
          {toDate === '' ? t('rowLock.toRequired') : t('rowLock.toHint')}
        </Text>

        {error !== null && toDate !== '' && (
          <Text size="sm" c="statusError" role="alert" data-row-lock-error>
            {lockFormErrorText(error)}
          </Text>
        )}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={close} disabled={create.isPending}>
            {t('grid.confirmCancel')}
          </Button>
          <Button onClick={submit} disabled={error !== null} loading={createLoading} data-row-lock-save>
            {t('rowLock.lockVerb')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
