import type { JSX } from 'react';
import { Button, Group, Modal, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import type { PermitTypeColumn } from '../../api/types';
import { fieldName } from './headerRoles';
import { Note } from './Note';
import type { PublishedFieldUse } from './useHeaderUsage';

export interface HeaderFieldRefusalProps {
  readonly kind: 'remove' | 'retype';
  readonly column: PermitTypeColumn;
  readonly use: PublishedFieldUse;
  readonly permitCount: number;
  readonly onMakeOptional: () => void;
  readonly onAddField: () => void;
  readonly onClose: () => void;
}

/** Why a published header field stays as it is, and what can be done instead. The draft is not changed. */
export function HeaderFieldRefusal({ kind, column, use, permitCount, onMakeOptional, onAddField, onClose }: HeaderFieldRefusalProps): JSX.Element {
  useRestoreFocus(true);
  const name = fieldName(column);
  const removing = kind === 'remove';
  const counted = use.permits !== null && use.permits > 0;
  const params = { name, count: use.permits ?? 0, total: permitCount };
  const why = removing
    ? counted
      ? t('permits.editor.header.refusal.removeUsed', params)
      : t('permits.editor.header.refusal.removePublished', params)
    : counted
      ? t('permits.editor.header.refusal.retypeUsed', params)
      : t('permits.editor.header.refusal.retypePublished', params);
  return (
    <Modal
      opened
      onClose={onClose}
      title={removing ? t('permits.editor.header.refusal.removeTitle', params) : t('permits.editor.header.refusal.retypeTitle', params)}
    >
      <Stack gap="md">
        <Note tone="error" role="alert" title={why}>
          <Text size="sm">{t('permits.editor.header.refusal.kept')}</Text>
        </Note>
        <Text size="sm">{removing ? t('permits.editor.header.refusal.removeAdvice') : t('permits.editor.header.refusal.retypeAdvice')}</Text>
        <Group justify="flex-end" gap="xs">
          {removing && column.required && !column.key && (
            <Button variant="default" onClick={onMakeOptional}>
              {t('permits.editor.header.refusal.makeOptional')}
            </Button>
          )}
          {!removing && (
            <Button variant="default" onClick={onAddField}>
              {t('permits.editor.header.refusal.addField')}
            </Button>
          )}
          <Button onClick={onClose} data-autofocus>
            {t('common.close')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
