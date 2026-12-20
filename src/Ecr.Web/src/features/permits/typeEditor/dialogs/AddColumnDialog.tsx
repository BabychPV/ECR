import { useEffect, useState, type FormEvent, type JSX } from 'react';
import { Button, Group, Modal, Stack, Text } from '@mantine/core';
import type { PermitTypeColumn } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { ColumnFields } from './ColumnFields';
import type { UnitOption } from './names';
import { ReservedColumnCode, buildColumn, emptyDraftColumn, type DraftColumn } from './ops';

/**
 * The "Add a column" dialog (mockup `add-column`; Permits, PM-08c): name, type, unit, "required".
 *
 * Self-contained: reads nothing from the network, knows nothing about the editor page state. The result is
 * a ready request column (`onApply`); where it goes in the type is decided by the host (`draftModel.addColumn`).
 *
 * ⚠ The column code is issued from the name and made unique against `existingCodes` (case-insensitive) and
 * the reserved `PERMIT`; the person does not enter it, the mockup has no code field.
 * ⛔ A column in the dialog is never a key: the table key is set by the wizard, and after publication it
 * does not change (`keyChanged`).
 */
export interface AddColumnDialogProps {
  readonly opened: boolean;

  /** Table the column is added to (for the label). */
  readonly tableCode: string;

  /** Codes of table columns that already exist. */
  readonly existingCodes: readonly string[];
  readonly units: readonly UnitOption[];
  readonly onApply: (column: PermitTypeColumn) => void;
  readonly onClose: () => void;
}

export function AddColumnDialog({
  opened,
  tableCode,
  existingCodes,
  units,
  onApply,
  onClose,
}: AddColumnDialogProps): JSX.Element {
  const [draft, setDraft] = useState<DraftColumn>(() => emptyDraftColumn());
  const [showError, setShowError] = useState(false);
  useRestoreFocus(opened);

  // ⚠ Reset on EVERY open: the previous column's name in the field is the quietest way to
  // add a column the person did not intend to add a second time.
  useEffect(() => {
    if (!opened) return;

    setDraft(emptyDraftColumn());
    setShowError(false);
  }, [opened]);

  function submit(event: FormEvent): void {
    event.preventDefault();

    if (draft.name.trim().length === 0) {
      setShowError(true);
      document.getElementById('pm-ac-name')?.focus();

      return;
    }

    const used = new Set<string>([ReservedColumnCode, ...existingCodes]);
    onApply(buildColumn(draft, existingCodes.length + 1, used));
    onClose();
  }

  return (
    <Modal opened={opened} onClose={onClose} title={t('permits.editor.dialogs.addColumn.title')}>
      <form onSubmit={submit} noValidate>
        <Stack gap="md">
          <Text size="sm" c="dimmed">
            {t('permits.editor.dialogs.addColumn.intro', { table: tableCode })}
          </Text>

          <ColumnFields
            idPrefix="pm-ac"
            nameLabel={t('permits.editor.dialogs.col.nameEn')}
            value={draft}
            units={units}
            showKey={false}
            autoFocusName
            nameError={
              showError && draft.name.trim().length === 0
                ? t('permits.editor.dialogs.col.nameRequired')
                : undefined
            }
            onChange={(patch) => {
              setDraft((current) => ({ ...current, ...patch }));
            }}
          />

          <Group justify="flex-end" gap="xs">
            <Button variant="default" onClick={onClose}>
              {t('common.cancel')}
            </Button>
            <Button type="submit" variant="filled">
              {t('permits.editor.dialogs.addColumn.apply')}
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}
