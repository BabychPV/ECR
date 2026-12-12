import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { setSourceEntityKeyAttribute } from './sourceEntityApi';

/**
 * Види, рядки яких зіставляються з ECR за ключем (PI-FLOW-C2, AC-8): вʼюха й шаблони — рядок = елемент чи подія.
 * `e.ID` AF ненадійний (після переїзду сервера ID змінились), тож ключем може бути атрибут, напр. `IssueId`.
 */
export const KeyedKinds: ReadonlySet<string> = new Set(['TemplateView', 'ElementTemplate', 'EventTemplate']);

/**
 * Атрибут бізнес-ключа наявної сутності збору (`PUT /api/v1/sources/{id}/key-attribute`, PI-FLOW-C2 AC-8).
 *
 * ⚠ Порожнє поле — `null` (зіставлення за ID PI), а не порожній рядок: порожній сервер відхиляє (422).
 * ⚠ Викликач монтує форму на відкриття (з `key` сутності) — чернетка стартує з чинного значення.
 */
export function KeyAttributeModal({
  entityId,
  entityLabel,
  current,
  onClose,
  onSaved,
}: {
  readonly entityId: number;
  readonly entityLabel: string;
  readonly current: string | null;
  readonly onClose: () => void;
  readonly onSaved: () => void;
}): JSX.Element {
  const [value, setValue] = useState(current ?? '');

  const save = useMutation({
    // ⚠ Відмову показує `ErrorAlert` у рендері — без `handled` сітка додала б тост (L9-01).
    meta: { handled: true },
    mutationFn: (keyAttribute: string | null) => setSourceEntityKeyAttribute(entityId, keyAttribute),
    onSuccess: () => {
      showDone(t('piflow.keyAttributeSaved'));
      onSaved();
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  return (
    <Modal opened onClose={onClose} title={t('piflow.keyAttributeTitle', { entity: entityLabel })}>
      <Stack gap="sm" data-key-attribute-form={entityId}>
        <TextInput
          label={t('piflow.keyAttribute')}
          placeholder={t('piflow.keyAttributePlaceholder')}
          description={t('piflow.keyAttributeHint')}
          maxLength={128}
          value={value}
          onChange={(event) => setValue(event.currentTarget.value)}
          data-key-attribute-input=""
        />

        {save.error !== null && <ErrorAlert error={save.error} />}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            loading={saving}
            onClick={() => {
              if (save.isPending) return;
              const trimmed = value.trim();
              save.mutate(trimmed.length === 0 ? null : trimmed);
            }}
            data-key-attribute-save=""
          >
            {t('common.save')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
