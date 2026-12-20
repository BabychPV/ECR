import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, Text, TextInput } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { language, t } from '@/shared/i18n';
import { showDone } from '@/shared/ui/notify';
import { showListChangeError } from '../lists/listErrors';
import type { PermitListValue } from '../lists/listsApi';
import { valueLabels } from '../lists/listsModel';
import { useChangeListItems } from '../lists/useLists';

export interface AddValueDialogProps {
  /** List key (`shared:…` or `type:…`). */
  readonly listKey: string;
  /** A shared reference list or a list only of this type: the explanation of who will have the value available depends on this. */
  readonly scope: 'shared' | 'type';
  /** Reference list code for the explanation of the shared list. */
  readonly listName: string;
  /** The new value is already in the list and the pickers were re-read: the form sets it into the field. */
  readonly onAdded: (item: PermitListValue) => void;
  readonly onClose: () => void;
}

/** The new value among the response: the newest record with the entered English label (if the label did not match — the last). */
export function addedItem(items: readonly PermitListValue[], text: string): PermitListValue | undefined {
  const wanted = text.trim().toLowerCase();
  const matching = items.filter((item) => (item.displayL10n.en ?? '').trim().toLowerCase() === wanted);
  const pool = matching.length > 0 ? matching : items;

  return pool.reduce<PermitListValue | undefined>((best, item) => (best === undefined || item.id > best.id ? item : best), undefined);
}

/**
 * "Not in the list? Add a value…" (mockup `screens-permits.js`): a dialog with one field. The value is written to the SHARED
 * reference list (all types will see it) or to a list only of this type — by the column's scope; rights are checked by the server
 * (`PUT /permit-lists/{key}/items`), and the button in the form is shown only with the right (`editable` of the list).
 */
export function AddValueDialog({ listKey, scope, listName, onAdded, onClose }: AddValueDialogProps): JSX.Element {
  const change = useChangeListItems(listKey);
  const saving = usePendingLoading(change.isPending);
  const [text, setText] = useState('');

  function submit(): void {
    if (change.isPending || text.trim() === '') return;
    change.mutate([{ action: 'Add', id: null, displayL10n: valueLabels(text, undefined, language()) }], {
      onSuccess: (detail) => {
        const item = addedItem(detail.items, text);
        showDone(t('permits.page.addValue.added'));
        if (item !== undefined) onAdded(item);
        onClose();
      },
      onError: (error) => showListChangeError(error, listName, text),
    });
  }

  return (
    <Modal
      opened
      onClose={onClose}
      title={t('permits.page.addValue.title')}
      closeButtonProps={{ 'aria-label': t('permits.page.addValue.close') }}
      centered
    >
      <form
        onSubmit={(event) => {
          event.preventDefault();
          event.stopPropagation();
          submit();
        }}
      >
        <Stack gap="md">
          <Text size="sm" c="dimmed">
            {scope === 'shared' ? t('permits.page.addValue.sharedNote', { name: listName }) : t('permits.page.addValue.typeNote')}
          </Text>
          <TextInput
            label={t('permits.page.addValue.label')}
            value={text}
            maxLength={256}
            required
            data-autofocus
            onChange={(event) => setText(event.currentTarget.value)}
          />
          <Group justify="flex-end" gap="xs">
            <Button variant="default" onClick={onClose}>
              {t('permits.page.addValue.cancel')}
            </Button>
            <Button type="submit" loading={saving} disabled={text.trim() === ''}>
              {t('permits.page.addValue.submit')}
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}
