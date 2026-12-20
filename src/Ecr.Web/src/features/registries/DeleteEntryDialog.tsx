import type { JSX } from 'react';
import { Badge, Button, Group, List, Stack, Text } from '@mantine/core';
import type { RegistryEntryDto } from '@/api/types';
import { entryReferenceKinds, entryReferences } from '@/features/registries/api';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { problemText } from '@/shared/ui/problemText';

/**
 * Confirmation of registry entry deletion and — on a `ECR-REG-0409` refusal — the same dialog in
 * the "blocked" state (extracted from `RegistriesPage` to go in a lazy chunk, D-132).
 *
 * ⛔ There are deliberately no two dialogs here: "confirm" and "cannot, because N
 * cells reference the entry" are two states of one conversation, and the person must not look for the reason in a banner that drifted
 * into some corner.
 *
 * ⛔ X-23: here stood a bare `<Modal>` with the heading "Remove" without the entry name and focus on
 * the cross. Now — `ConfirmModal`: the entry name in the heading, focus on "Cancel". The
 * "blocked" state is the same dialog with an unavailable confirm and an action that is really possible.
 */
export function DeleteEntryDialog({
  entry,
  error,
  isPending,
  isTemporal,
  onConfirm,
  onClose,
  onValidity,
}: {
  /** The entry whose deletion is confirmed (`FR-8.6`); `null` — the dialog is closed. */
  entry: RegistryEntryDto | null;
  /** Deletion error (`useDeleteRegistryEntry().error`). */
  error: unknown;
  isPending: boolean;
  isTemporal: boolean;
  onConfirm: (entry: RegistryEntryDto) => void;
  onClose: () => void;
  /** "Validity window" instead of a retry — the entry is retired by a date (`FR-8.5`). */
  onValidity: (entry: RegistryEntryDto | null) => void;
}): JSX.Element {
  // ⛔ Non-`null` means "refused because N cells reference the entry". It is
  // this number, not the refusal text, that decides WHAT to show instead of "retry".
  const blocked = entryReferences(error);

  // ⛔ V-08: WHO references — cells, other entries, methodology constants.
  const blockedBy = entryReferenceKinds(error);

  return (
    <ConfirmModal
      opened={entry !== null}
      title={t('registries.deleteEntryTitle', { code: entry?.code ?? '' })}
      text={blocked === null ? entry?.display : undefined}
      verb={t('common.delete')}
      confirmDisabled={blocked !== null}
      isPending={isPending}
      onConfirm={() => {
        if (entry !== null) onConfirm(entry);
      }}
      onClose={onClose}
    >
      {blocked !== null && (
        <Stack gap="sm">
          {/* ⚠ The refusal text is the SERVER's, if the server localized it
              (`messageKey`), otherwise the catalog name (`ФВ-14.9a`). Next to it — the number of references itself, because
              it is the measure of the consequence. */}
          <Group gap="xs">
            <Badge color="statusWarning">{blocked}</Badge>
            <Text size="sm">{problemText(error).detail ?? problemText(error).title}</Text>
          </Group>

          {/* ⛔ V-08: the breakdown of references by kind — where to go to fix it. */}
          {blockedBy.length > 0 && (
            <List size="sm" aria-label={t('registries.referencedBy')}>
              {blockedBy.map(({ kind, count }) => (
                <List.Item key={kind}>
                  {t(`registries.referenceKind.${kind}`)}: {count}
                </List.Item>
              ))}
            </List>
          )}

          {/* ⛔ Instead of "retry". A retry will give the same refusal: what must change
              is not the request but the intent — the entry is retired by a date
              (`ФВ-8.5`), and then historical documents stay readable. */}
          {isTemporal && (
            <Group justify="flex-start">
              <Button variant="light" onClick={() => onValidity(entry)}>
                {t('registries.validity')}
              </Button>
            </Group>
          )}
        </Stack>
      )}
    </ConfirmModal>
  );
}
