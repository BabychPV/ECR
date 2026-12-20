import { useState, type JSX } from 'react';
import { Alert, Button, Checkbox, Group, Modal, Select, Stack, Textarea } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { AffectedRowsResponse, RegistryDefDto, RegistrySourceKind } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/**
 * The master-source switching dialog (`SourceKindSwitch` loads it as a lazy chunk, D-132).
 *
 * Switching the master source by a **set** of registries (`ФВ-13.10`, `ФВ-11.4`).
 *
 * ⛔ The set is composed by a person, not by the system. There is deliberately no "registry group"
 * entity: a group is a fact of one switch, not a property of a registry.
 * A year after the transition the "group" field would stay on every new
 * registry, and nobody would know what to write there.
 *
 * ⚠ All or nothing. An unknown code rejects the whole operation, and the check
 * "no open period" is done once for the whole set: half a block
 * in one mode and half in another is worse than a refusal.
 */
export function SourceKindSwitchDialog({
  registries,
  opened,
  onClose,
}: {
  registries: RegistryDefDto[];
  opened: boolean;
  onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [codes, setCodes] = useState<string[]>([]);
  const [kind, setKind] = useState<RegistrySourceKind>('Local');
  const [reason, setReason] = useState('');

  const send = useMutation({
    mutationFn: () =>
      apiFetch<AffectedRowsResponse>('/api/v1/registries/source-kind', {
        method: 'PUT',
        body: JSON.stringify({ registryCodes: codes, sourceKind: kind, reason: reason.trim() }),
      }),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.list() });
      onClose();
      setCodes([]);
      setReason('');
      showDone(t('registries.sourceSwitched', { count: result.affectedRows }));
    },

    // ⚠ An open period comes as `ECR-REG-0422` with an explanation of why exactly
    // switching is not possible now. We show it, not "failed".
    onError: showApiError,
  });

  return (
    <Modal
      opened={opened}
      onClose={() => onClose()}
      title={t('registries.sourceSwitch')}
      size="lg"
    >
      <Alert color="statusWarning" title={t('registries.sourceSwitchHint')}>
        {t('registries.sourceSwitchWarning')}
      </Alert>

      <Checkbox.Group mt="md" value={codes} onChange={setCodes} label={t('registries.title')}>
        <Stack gap="xs" mt="xs">
          {registries.map((registry) => (
            <Checkbox
              key={registry.code}
              value={registry.code}
              label={`${localized(registry.nameL10n) || registry.code} (${registry.code}) · ${registry.sourceKind}`}
            />
          ))}
        </Stack>
      </Checkbox.Group>

      <Select
        mt="md"
        label={t('registries.sourceKind')}
        data={['External', 'Hybrid', 'Local']}
        value={kind}
        onChange={(value) => setKind((value ?? 'Local') as RegistrySourceKind)}
        allowDeselect={false}
      />

      {/* ⛔ The reason is mandatory: a year later the question "why was this
          set switched together" is the only one that will have to be answered, and the answer must
          be in the log, not in someone's memory. */}
      <Textarea
        mt="md"
        label={t('workflow.reason')}
        description={t('registries.sourceReasonHint')}
        value={reason}
        onChange={(event) => setReason(event.currentTarget.value)}
        autosize
        minRows={2}
      />

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={() => onClose()}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={codes.length === 0 || reason.trim().length === 0}
          loading={send.isPending}
          onClick={() => {
            // ⛔ B149 (KIT §6.9): the owner keeps the dialog mounted, closing does not reset the choice and reason — the button
            // of a closed `Modal` (~200 ms in the DOM) switched the registries' source after "Cancel".
            if (!opened || send.isPending) return;
            send.mutate();
          }}
        >
          {t('registries.sourceSwitch')}
        </Button>
      </Group>
    </Modal>
  );
}
