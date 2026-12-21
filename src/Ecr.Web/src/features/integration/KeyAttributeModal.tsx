import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { setSourceEntityKeyAttribute } from './sourceEntityApi';

/**
 * Kinds whose rows are matched to ECR by key (PI-FLOW-C2, AC-8): a view and templates — a row = an element or an event.
 * AF `e.ID` is unreliable (IDs changed after a server move), so the key can be an attribute, e.g. `IssueId`.
 */
export const KeyedKinds: ReadonlySet<string> = new Set(['TemplateView', 'ElementTemplate', 'EventTemplate']);

/**
 * The business key attribute of an existing collection entity (`PUT /api/v1/sources/{id}/key-attribute`, PI-FLOW-C2 AC-8).
 *
 * ⚠ An empty field is `null` (matching by PI ID), not an empty string: the server rejects an empty one (422).
 * ⚠ The caller mounts the form on opening (with the entity `key`) — the draft starts from the current value.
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
    // ⚠ The refusal is shown by `ErrorAlert` in render — without `handled` the net would add a toast (L9-01).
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
