import { useState, type JSX } from 'react';
import { Button, Checkbox, Group, Modal, Stack, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { createRegistry } from './api';

/** A field of the registry creation form that may be missing for sending. */
type MissingRegistryField = 'code' | 'name';

/** The label key for each missing field — the same as in the `label` of the fields below. */
export const RegistryFieldLabelKey: Record<MissingRegistryField, string> = {
  code: 'registries.code',
  name: 'registries.name',
};

/**
 * What the registry creation form lacks to be sent.
 *
 * ⛔ A pure function for the same reason as `createProjectMissingFields`: from
 * one check come two promises — a disabled button and the line
 * `StillNeeded` — and they must not diverge.
 */
export function createRegistryMissingFields(form: {
  code: string;
  name: string;
}): MissingRegistryField[] {
  const missing: MissingRegistryField[] = [];

  if (form.code.trim().length === 0) missing.push('code');
  if (form.name.trim().length === 0) missing.push('name');

  return missing;
}

/**
 * Creating a registry from scratch (directive №11, T4).
 *
 * ⛔ U-18: before this the dialog lived inside `RegistriesPage` and had a DIFFERENT
 * contract from "New project": the confirm button was labelled "New registry"
 * (like the heading and the button that opened it — three identical labels, none
 * says what will happen), disabled without explanation, fields not marked, and there was no "Cancel"
 * at all. Now — the same contract as in `CreateProjectModal`:
 * required fields with `required`, the `StillNeeded` line, "Cancel" and "Save".
 *
 * ⚠ "Save", not "Create": in the product form confirmations are labelled
 * `common.save` (23 uses, `common.create` does not exist), and that is how
 * "New project" is already labelled.
 */
export function CreateRegistryModal({
  opened,
  onClose,
  onCreated,
}: {
  opened: boolean;
  onClose: () => void;
  onCreated: (code: string) => void;
}): JSX.Element {
  const queryClient = useQueryClient();

  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const [isTemporal, setIsTemporal] = useState(false);

  const create = useMutation({
    mutationFn: () =>
      createRegistry({
        code,
        nameL10n: { en: name },
        isTemporal,
      }),
    onSuccess: async (created) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.list() });
      setCode('');
      setName('');
      setIsTemporal(false);
      onClose();
      onCreated(created.code);
      showDone(t('registries.created'));
    },
    onError: showApiError,
  });

  const missingFields = createRegistryMissingFields({ code, name });

  return (
    <Modal opened={opened} onClose={onClose} title={t('registries.newRegistryTitle')}>
      <Stack gap="sm">
        <TextInput
          required
          label={t('registries.code')}
          description={t('registries.registryCodeHint')}
          value={code}
          onChange={(event) => setCode(event.currentTarget.value)}
          data-autofocus
        />

        <TextInput
          required
          label={t('registries.name')}
          value={name}
          onChange={(event) => setName(event.currentTarget.value)}
        />

        {/* ⛔ The decision is made ONCE at creation: changing it for a
            registry with data would reinterpret already entered entries. */}
        <Checkbox
          label={t('registries.temporalField')}
          description={t('registries.temporalFieldHint')}
          checked={isTemporal}
          onChange={(event) => setIsTemporal(event.currentTarget.checked)}
        />
      </Stack>

      <StillNeeded fields={missingFields.map((field) => t(RegistryFieldLabelKey[field]))} />

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          disabled={missingFields.length > 0}
          loading={create.isPending}
          onClick={() => {
            // ⛔ B149 (KIT §6.9): the owner keeps the dialog mounted, closing does not reset the form — the button of a closed `Modal`
            // (~200 ms in the DOM) created the registry after "Cancel".
            if (!opened || create.isPending) return;
            create.mutate();
          }}
        >
          {t('common.save')}
        </Button>
      </Group>
    </Modal>
  );
}
