import { useState, type JSX } from 'react';
import { Button, Checkbox, Group, Modal, SegmentedControl, Stack, Text, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { meetsGrant, type GrantLevelName } from '@/features/workflow/grantLevels';
import { t } from '@/shared/i18n';
import { can, type MeDto } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import {
  setRegistrySyncPolicy,
  type RegistryMissingPolicy,
  type RegistrySyncPolicy,
  type SourceEntityWithPolicy,
} from './registrySyncPolicyApi';

/**
 * Three sync responses to "item disappeared in the source", from soft to hard.
 * ⚠ Keys are literals, not a template: the catalog guard sees only literals.
 */
const MissingPolicies: readonly { value: RegistryMissingPolicy; label: () => string; hint: () => string }[] = [
  {
    value: 'MarkOrphaned',
    label: () => t('sources.syncPolicyMarkOrphaned'),
    hint: () => t('sources.syncPolicyMarkOrphanedHint'),
  },
  { value: 'Ignore', label: () => t('sources.syncPolicyIgnore'), hint: () => t('sources.syncPolicyIgnoreHint') },
  {
    value: 'Deactivate',
    label: () => t('sources.syncPolicyDeactivate'),
    hint: () => t('sources.syncPolicyDeactivateHint'),
  },
];

/**
 * Whether the user can change the sync policy of the reference `registryDefId`.
 *
 * ⛔ Mirror of `SetSourceEntityRegistryPolicyHandler`: `Integration.Manage` AND
 * (`Registry.EditData` OR a `Write`+ grant on `Registry:{id}`, `RegistryAccess`).
 * The `Deactivate` policy disables reference records on behalf of the sync: that changes
 * its data, and the integration right alone is not enough. Deny wins (ФВ-6.6).
 */
export function canEditRegistrySyncPolicy(me: MeDto | undefined, registryDefId: number): boolean {
  if (me === undefined || !can(me, 'Integration.Manage')) return false;
  if (can(me, 'Registry.EditData')) return true;

  const key = `Registry:${String(registryDefId)}`;
  if ((me.denies ?? []).includes(key)) return false;

  const level = (me.grants ?? {})[key] as GrantLevelName | undefined;
  return level !== undefined && meetsGrant(level, 'Write');
}

/** An empty attribute field means "do not synchronize" (`null`), not an empty name. */
function attribute(value: string): string | null {
  const trimmed = value.trim();
  return trimmed.length === 0 ? null : trimmed;
}

/**
 * Sync policy of the reference from AF for the collection entity (`D-212`,
 * `PUT /api/v1/sources/{id}/registry/policy`).
 *
 * ⚠ `current` is the CURRENT policy from the row of the `GET /api/v1/sources` list
 * (`SourceEntityStatus` carries it in required fields). `PUT` is a full replacement,
 * so a form that started from the default would silently wipe the date attributes.
 *
 * ⚠ The draft lives as long as the form is mounted: the caller mounts it on
 * open (with the entity `key`), so every opening starts from the current policy.
 */
export function RegistrySyncPolicyModal({
  entityId,
  entityLabel,
  current,
  opened,
  onClose,
  onSaved,
}: {
  readonly entityId: number;
  readonly entityLabel: string;
  readonly current: RegistrySyncPolicy;
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly onSaved: (entity: SourceEntityWithPolicy) => void;
}): JSX.Element {
  const [missing, setMissing] = useState<RegistryMissingPolicy>(current.onMissingInSource);
  const [validFrom, setValidFrom] = useState(current.validFromAttribute ?? '');
  const [validTo, setValidTo] = useState(current.validToAttribute ?? '');
  const [inclusive, setInclusive] = useState(current.validToInclusive);

  const save = useMutation({
    // ⚠ The refusal is shown by `ErrorAlert` in the render: without `handled` the grid would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: (policy: RegistrySyncPolicy) => setRegistrySyncPolicy(entityId, policy),
    onSuccess: (entity) => {
      showDone(t('sources.syncPolicySaved'));
      onSaved(entity);
      onClose();
    },
  });

  // An "up to inclusive" bound without an end attribute means nothing: the server refuses (422).
  const hasValidTo = validTo.trim().length > 0;

  return (
    <Modal opened={opened} onClose={onClose} title={t('sources.syncPolicyTitle', { entity: entityLabel })} size="lg">
      <Stack gap="sm" data-sync-policy={entityId}>
        <Text size="sm" c="dimmed">
          {t('sources.syncPolicyHint')}
        </Text>

        {/* ⚠ SegmentedControl, not Radio: Radio styles are pruned (`mantineCssPrune.ts`),
            bringing them back costs +1 KB in the entry CSS and DocumentPage beyond the D-132 limit (251/250). */}
        <Stack gap="xs">
          <Text size="sm" fw={500} id={`sync-policy-missing-${String(entityId)}`}>
            {t('sources.syncPolicyMissing')}
          </Text>
          <SegmentedControl
            aria-labelledby={`sync-policy-missing-${String(entityId)}`}
            value={missing}
            onChange={(value) => setMissing(value as RegistryMissingPolicy)}
            data={MissingPolicies.map((policy) => ({ value: policy.value, label: policy.label() }))}
            data-sync-policy-missing=""
          />
          <Text size="xs" c="dimmed" data-sync-policy-option={missing}>
            {MissingPolicies.find((policy) => policy.value === missing)?.hint()}
          </Text>
        </Stack>

        <Text size="xs" c="dimmed">
          {t('sources.syncPolicyAttributeHint')}
        </Text>
        <Group grow align="flex-start">
          <TextInput
            label={t('sources.syncPolicyValidFrom')}
            value={validFrom}
            onChange={(event) => setValidFrom(event.currentTarget.value)}
            data-sync-policy-valid-from=""
          />
          <TextInput
            label={t('sources.syncPolicyValidTo')}
            value={validTo}
            onChange={(event) => setValidTo(event.currentTarget.value)}
            data-sync-policy-valid-to=""
          />
        </Group>
        <Checkbox
          label={t('sources.syncPolicyValidToInclusive')}
          checked={hasValidTo && inclusive}
          disabled={!hasValidTo}
          onChange={(event) => setInclusive(event.currentTarget.checked)}
          data-sync-policy-inclusive=""
        />

        {save.error !== null && <ErrorAlert error={save.error} />}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            loading={save.isPending}
            onClick={() => {
              // B145b (KIT §6.9): a dialog that has closed stays in the DOM for ~200 ms: its button does not save a second time.
              if (!opened || save.isPending) return;
              save.mutate({
                onMissingInSource: missing,
                validFromAttribute: attribute(validFrom),
                validToAttribute: attribute(validTo),
                validToInclusive: hasValidTo && inclusive,
              });
            }}
            data-sync-policy-save=""
          >
            {t('common.save')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
