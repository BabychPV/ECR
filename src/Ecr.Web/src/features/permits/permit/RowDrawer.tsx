import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Drawer, Group, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ReadersQuestionAlert } from '@/features/registries/readers/ReadersQuestionAlert';
import { useSaveWithReaders } from '@/features/registries/readers/useSaveWithReaders';
import { serverMessage } from '@/features/registries/rc816/serverMessage';
import { saveBatch, type RegistryBatchItem, type RegistryBatchResult } from '@/features/registries/rows/api';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { showApiError, showDone, showUndo } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import type { Permit } from '../api/types';
import { requiredColumns, validateRow } from '../lib/rowForm';
import { listKeyOf } from '../lists/listsModel';
import { usePermitListIndex } from '../lists/useLists';
import { textOf } from '../typeEditor/labels';
import { AddValueDialog } from './AddValueDialog';
import {
  deleteRowItem,
  fieldProblem,
  initialForm,
  labelOfId,
  newRowItem,
  toRowValues,
  updateRowItem,
  type FieldProblem,
  type FormValues,
  type LoadedRow,
  type PermitField,
} from './model';
import { permitKeys, usePickerData } from './usePermitData';
import { RowFields } from './RowFields';
import './permit.css';

export interface RowDrawerProps {
  readonly permit: Permit;
  readonly registryCode: string;
  readonly tableName: string;
  readonly fields: readonly PermitField[];
  /** All table rows (for the duplicate-key check). */
  readonly rows: readonly LoadedRow[];
  /** The row being edited; `null` — a new one. */
  readonly loaded: LoadedRow | null;
  readonly readOnly: boolean;
  /** "Save and add next" asks for a new-row form; `onClose` — close the drawer. */
  readonly onAddNext: () => void;
  readonly onClose: () => void;
}

function problemText(problem: FieldProblem): string {
  switch (problem) {
    case 'notNumber':
      return t('permits.page.row.notNumber');
    case 'notInteger':
      return t('permits.page.row.notInteger');
    case 'notDate':
      return t('permits.page.row.notDate');
  }
}

/** Field errors from the batch response: `field` → server text; without a field — for the whole form. */
export function resultErrors(result: RegistryBatchResult): { fields: Record<string, string>; form: string[] } {
  const fields: Record<string, string> = {};
  const form: string[] = [];
  for (const row of result.rows) {
    for (const error of row.errors) {
      const text = serverMessage(error.messageKey, error.params);
      if (error.field === null || error.field === '') form.push(text);
      else fields[error.field] = text;
    }
  }
  return { fields, form };
}

/**
 * Permit table row drawer (mockup `ctx.panel('*')`): a new row and editing, required-field and duplicate
 * key check before sending (`rowForm`), a list from three scopes (`pickerScope`), "Save and add next", deletion with "Undo".
 * A finished permit opens the row read-only.
 */
export function RowDrawer({
  permit,
  registryCode,
  tableName,
  fields,
  rows,
  loaded,
  readOnly,
  onAddNext,
  onClose,
}: RowDrawerProps): JSX.Element {
  const queryClient = useQueryClient();
  // The drawer lives only while open (`?panel=`): after closing, focus goes to the button that opened it (PA-U-03).
  useRestoreFocus(true);
  const isNew = loaded === null;
  // Snapshot of values at the moment of opening: the "what changed" comparison must not drift with a background re-read of rows.
  const [original] = useState<FormValues>(() => initialForm(fields, loaded ?? undefined));
  const [form, setForm] = useState<FormValues>(original);
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [formErrors, setFormErrors] = useState<string[]>([]);
  const picker = usePickerData(permit, fields, true);
  // The list of lists is one request, the cache is shared with the "Lists" screen; needed only by those who can write rows.
  const lists = usePermitListIndex(!readOnly);
  const [adding, setAdding] = useState<{ field: PermitField; key: string; scope: 'shared' | 'type'; name: string } | null>(null);
  // D03: typed values are not dropped by Esc, a click beside the drawer or "Close" without a question; leaving the page asks too (UnsavedGuard).
  const [discarding, setDiscarding] = useState(false);
  const dirty = !readOnly && fields.some(({ column }) => (form[column.code] ?? '') !== (original[column.code] ?? ''));
  const dirtyRef = useRef(dirty);
  dirtyRef.current = dirty;
  useEffect(
    () => registerUnsavedSource(`permit-row-${registryCode}-${String(permit.id)}`, { hasUnsaved: () => dirtyRef.current }),
    [registryCode, permit.id],
  );
  // A reload or a closed tab: the browser's own question, as in the document header.
  useEffect(() => {
    if (!dirty) return undefined;
    const onUnload = (event: BeforeUnloadEvent): void => event.preventDefault();
    window.addEventListener('beforeunload', onUnload);

    return () => window.removeEventListener('beforeunload', onUnload);
  }, [dirty]);

  /** The "Add a value…" action for a field: only a shared list and a list of this type, and only when the server says `editable`. */
  function addValueFor(field: PermitField): (() => void) | null {
    const tableCode = permit.tables.find((candidate) => candidate.registryCode === registryCode)?.code;
    if (tableCode === undefined) return null;
    const scope = field.source.listScope;
    const key = listKeyOf(scope, permit.typeCode, tableCode, field.column.code, field.source.listRegistryCode);
    const list = key === null ? undefined : lists.data?.find((candidate) => candidate.key === key);
    if (key === null || list === undefined || !list.editable) return null;
    const kind = scope === 'SharedRegistry' ? 'shared' : 'type';

    return () => setAdding({ field, key, scope: kind, name: textOf(list.nameL10n) || (field.source.listRegistryCode ?? key) });
  }

  function leave(): void {
    if (dirty) setDiscarding(true);
    else onClose();
  }

  function refresh(): void {
    void queryClient.invalidateQueries({ queryKey: permitKeys.rows(registryCode, permit.id) });
    void queryClient.invalidateQueries({ queryKey: permitKeys.item(permit.id) });
  }

  const write = useMutation<RegistryBatchResult, Error, { items: readonly RegistryBatchItem[]; addNext: boolean }>({
    mutationKey: ['permits', 'item', permit.id, 'row', registryCode],
    mutationFn: ({ items }) => saveBatch(registryCode, items, false),
    onSuccess: (result, { addNext }) => {
      if (!result.applied) {
        const found = resultErrors(result);
        setErrors(found.fields);
        setFormErrors(found.form.length > 0 ? found.form : [t('permits.page.row.notSaved')]);
        return;
      }
      refresh();
      showDone(isNew ? t('permits.page.row.added') : t('permits.page.row.saved'));
      if (addNext) onAddNext();
      else onClose();
    },
    onError: showApiError,
  });
  // F246: a changed value of a row that exists - first which formulas and scripts read it.
  const change = loaded === null ? null : updateRowItem('save', loaded, fields, form, original);
  const checked = useSaveWithReaders(registryCode, Object.keys(change?.values ?? {}), !readOnly && !write.isPending, () => {
    // The row can be edited on while the question is open.
    if (change !== null && verify()) write.mutate({ items: [change], addNext: false });
  });
  const saving = usePendingLoading(write.isPending || checked.asking);

  const remove = useMutation<RegistryBatchResult, Error, LoadedRow>({
    mutationKey: ['permits', 'item', permit.id, 'row-delete', registryCode],
    mutationFn: (row) => saveBatch(registryCode, [deleteRowItem('delete', row)], false),
    onSuccess: (result, row) => {
      if (!result.applied) {
        setFormErrors(resultErrors(result).form.concat([t('permits.page.row.notDeleted')]));
        return;
      }
      refresh();
      onClose();
      // The server cannot "go back": cancellation recreates the row with the same values (new id).
      void showUndo(t('permits.page.row.deleted'), () => {
        void saveBatch(registryCode, [newRowItem('undo', permit.id, fields, initialForm(fields, row))], false)
          .then(refresh)
          .catch(showApiError);
      });
    },
    onError: showApiError,
  });

  function changeField(code: string, value: string): void {
    setForm((current) => ({ ...current, [code]: value }));
    setErrors((current) => {
      if (current[code] === undefined) return current;
      return Object.fromEntries(Object.entries(current).filter(([key]) => key !== code));
    });
  }

  /** Checks the form and says what is wrong in it. */
  function verify(): boolean {
    const found: Record<string, string> = {};
    const messages: string[] = [];

    for (const field of fields) {
      const problem = fieldProblem(field, form[field.column.code] ?? '');
      if (problem !== null) found[field.column.code] = problemText(problem);
    }

    const labelOf = (column: PermitField['column'], id: string): string | null =>
      labelOfId(fields.find((field) => field.column.code === column.code), picker.data, id);
    const verdict = validateRow(
      fields.map((field) => field.column),
      toRowValues(fields, form, labelOf),
      rows.map((row) => row.row),
      loaded?.row,
    );

    if (!verdict.ok) {
      if (verdict.kind === 'required') {
        // An unreadable value ("12abc") is empty for `validateRow`; its error is more specific than "Required".
        const unread = verdict.missing.filter((code) => found[code] === undefined);
        for (const code of unread) found[code] = t('permits.page.row.required');
        if (unread.length > 0) messages.push(t('permits.page.row.fillRequired'));
      } else {
        const names = fields.filter((field) => verdict.keyColumns.includes(field.column.code)).map((field) => field.column.label);
        messages.push(t('permits.page.row.duplicate', { columns: names.join(' + ') }));
      }
    }

    setErrors(found);
    setFormErrors(messages);

    return Object.keys(found).length === 0 && messages.length === 0;
  }

  function submit(addNext: boolean): void {
    if (write.isPending || readOnly || !verify()) return;

    if (loaded === null) write.mutate({ items: [newRowItem('save', permit.id, fields, form)], addNext });
    // Nothing changed: do not send an empty batch, just close.
    else if (change === null) onClose();
    else checked.request();
  }

  const title = isNew ? t('permits.page.row.newTitle') : String(loaded.row[fields[0]?.column.code ?? ''] ?? loaded.row.id);
  const subtitle = `${tableName} · ${permit.number}${readOnly ? ` · ${t('permits.page.row.readOnly')}` : ''}`;

  return (
    <Drawer
      opened
      onClose={leave}
      position="right"
      size="lg"
      // PA4-U-09: Esc in the nested "Add a value…" closes only it (both Modals listen for keydown on window).
      closeOnEscape={adding === null && !discarding}
      title={title}
      closeButtonProps={{ 'aria-label': t('permits.page.row.close') }}
    >
      <Stack gap="md">
        <Text size="sm" c="dimmed">
          {subtitle}
        </Text>
        {formErrors.length > 0 && <Banner tone="danger" text={formErrors.join(' ')} />}
        {picker.failed !== null && <Banner tone="warning" text={t('permits.page.row.pickersFailed')} />}
        <RowFields
          // A retired field: read only on a row that exists, absent from a new one.
          fields={isNew ? fields.filter((field) => field.source.isRetired !== true) : fields}
          form={form}
          errors={errors}
          onChange={changeField}
          readOnly={readOnly}
          picker={picker.data}
          pickerPending={picker.pending}
          addValue={addValueFor}
          isNew={isNew}
        />
        {requiredColumns(fields.map((field) => field.column)).length > 0 && !readOnly && (
          <Text size="xs" c="dimmed">
            {t('permits.page.row.requiredNote')}
          </Text>
        )}
        <ReadersQuestionAlert question={checked.question} />
        <Group justify="space-between" gap="xs">
          {loaded !== null && !readOnly ? (
            <Button variant="outline" color="statusError" disabled={remove.isPending} onClick={() => remove.mutate(loaded)}>
              {t('permits.page.row.delete')}
            </Button>
          ) : (
            <span />
          )}
          <Group gap="xs">
            <Button variant="default" onClick={leave}>
              {t('permits.page.row.close')}
            </Button>
            {!readOnly && isNew && (
              <Button variant="default" disabled={write.isPending} onClick={() => submit(true)}>
                {t('permits.page.row.saveNext')}
              </Button>
            )}
            {!readOnly && (
              <Button loading={saving} onClick={() => submit(false)}>
                {t('permits.page.row.save')}
              </Button>
            )}
          </Group>
        </Group>
      </Stack>
      <ConfirmModal
        opened={discarding}
        title={t('permits.groups.drawer.discardTitle')}
        text={t('permits.page.row.discardText')}
        verb={t('permits.groups.drawer.discardVerb')}
        cancelLabel={t('permits.groups.drawer.keepEditing')}
        onConfirm={onClose}
        onClose={() => setDiscarding(false)}
      />
      {adding !== null && (
        <AddValueDialog
          listKey={adding.key}
          scope={adding.scope}
          listName={adding.name}
          // The pickers have been re-read (the mutation waits for the cache reset): the new value becomes selected in the field it was added from.
          onAdded={(item) => changeField(adding.field.column.code, String(item.id))}
          onClose={() => {
            // PA4-U-02: the nested Modal is mounted already open, so Mantine does not do its own focus return (BODY).
            const code = adding.field.column.code;
            setAdding(null);
            window.setTimeout(() => {
              document.querySelector<HTMLElement>(`[data-add-value-field="${code}"] [data-add-value]`)?.focus({ preventScroll: true });
            }, 0);
          }}
        />
      )}
    </Drawer>
  );
}
