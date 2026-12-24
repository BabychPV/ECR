import { useState, type FormEvent, type JSX } from 'react';
import { Button, Group, Modal, Select, Stack, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import type { PermitTypeColumn } from '../../api/types';
import { codeFromName, uniqueCode } from '../dialogs/ops';
import { isValidCode, newColumn, type ColumnDataType } from '../draftModel';
import { headerTypeOptions } from './headerTypes';
import { Note } from './Note';

export interface AddHeaderFieldDialogProps {
  /** A flag is a Yes / No field: its type is not asked for. */
  readonly flag: boolean;
  readonly existingCodes: readonly string[];
  /** Permits that will have the new field empty; 0 - the sentence without a number. */
  readonly permitCount: number;
  readonly onApply: (field: PermitTypeColumn) => void;
  readonly onClose: () => void;
}

/** "Add a field" and "Add a flag" of the permit header: name, code (made from the name until the person writes one), type. */
export function AddHeaderFieldDialog({ flag, existingCodes, permitCount, onApply, onClose }: AddHeaderFieldDialogProps): JSX.Element {
  const [name, setName] = useState('');
  const [ownCode, setOwnCode] = useState<string | null>(null);
  const [dataType, setDataType] = useState<ColumnDataType>(flag ? 'Bool' : 'String');
  const [tried, setTried] = useState(false);
  useRestoreFocus(true);

  const code = ownCode ?? (name.trim() === '' ? '' : uniqueCode(codeFromName(name, 'snake', flag ? 'Flag' : 'Field'), existingCodes));
  const taken = existingCodes.some((existing) => existing.toLowerCase() === code.trim().toLowerCase());
  const nameError = name.trim() === '' ? t('permits.editor.dialogs.col.nameRequired') : undefined;
  const codeError = taken
    ? t('err.ECR-PRM-0422.headerFieldDuplicate', { item: code.trim() })
    : isValidCode(code.trim())
      ? undefined
      : t('err.ECR-PRM-0422.headerFieldCodeInvalid', { item: code.trim() });

  const submit = (event: FormEvent): void => {
    event.preventDefault();
    if (nameError !== undefined || codeError !== undefined) {
      setTried(true);
      document.getElementById(nameError !== undefined ? 'ph-add-name' : 'ph-add-code')?.focus();
      return;
    }
    onApply(newColumn(code.trim(), { en: name.trim() }, dataType));
    onClose();
  };

  return (
    <Modal opened onClose={onClose} title={flag ? t('permits.editor.header.add.flagTitle') : t('permits.editor.header.add.fieldTitle')}>
      <form onSubmit={submit} noValidate>
        <Stack gap="md">
          <TextInput
            id="ph-add-name"
            data-autofocus
            label={t('permits.editor.header.inspector.name')}
            value={name}
            error={tried ? nameError : undefined}
            onChange={(event) => setName(event.currentTarget.value)}
          />
          <TextInput
            id="ph-add-code"
            label={t('permits.editor.header.inspector.code')}
            description={t('permits.editor.header.inspector.codeHint')}
            value={code}
            error={(tried && nameError === undefined) || ownCode !== null ? codeError : undefined}
            onChange={(event) => setOwnCode(event.currentTarget.value === '' ? null : event.currentTarget.value)}
          />
          {flag ? (
            <Text size="sm" c="dimmed">
              {t('permits.editor.header.add.flagHint')}
            </Text>
          ) : (
            <Select
              label={t('permits.editor.header.inspector.type')}
              data={headerTypeOptions()}
              value={dataType}
              allowDeselect={false}
              onChange={(value) => {
                if (value !== null) setDataType(value as ColumnDataType);
              }}
            />
          )}
          <Text size="sm" c="dimmed">
            {permitCount > 0 ? t('permits.editor.header.add.emptyIn', { count: permitCount }) : t('permits.editor.header.add.empty')}
          </Text>
          <Note tone="warning" role="status">
            <Text size="sm">{t('permits.editor.header.notOnForm')}</Text>
          </Note>
          <Group justify="flex-end" gap="xs">
            <Button variant="default" onClick={onClose}>
              {t('common.cancel')}
            </Button>
            <Button type="submit">{flag ? t('permits.editor.header.add.flag') : t('permits.editor.header.add.field')}</Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}
