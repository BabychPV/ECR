import { useState, type JSX } from 'react';
import { Alert, Button, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import type { MappedFieldPreview } from '@/api/types';
import { collectedPointsBlockingDelete, deleteEntityFieldMap } from './api';
import { target } from './MappingGaps';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/**
 * Deleting a mapping from the preview row (`BE-27`, mockup `remove-mapping`).
 *
 * ⛔ Confirmation is MANDATORY, unlike the neighbouring `PauseResumeAction`,
 * and the difference is not cosmetic: a pause is reversible by the same button, while a deletion
 * is not. The form is taken from `ConfirmModal` (rule `L6`): the object name in the title,
 * a verb on the button, focus on "Cancel", the confirm button is `danger`.
 *
 * ⚠ The mutation is the row's OWN for each row - for the same reason as in
 * `PauseResumeAction`: otherwise the "loading" and the failure of one row would read
 * for the whole list at once.
 *
 * ⚠ Both consequences are named, and the first one with an address: "mapping deleted" tells nothing
 * to a person who will see an empty cell a minute later and not remember why
 * it is empty. The second one is a note: the value already lying in the cell
 * stays, and this is the most frequent question after a deletion.
 */
export function DeleteMappingAction({
  field,
}: {
  readonly field: MappedFieldPreview;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [opened, setOpened] = useState(false);

  const remove = useMutation({
    mutationFn: () => deleteEntityFieldMap(field.fieldMapId),
    onSuccess: async () => {
      setOpened(false);

      // ⚠ A key prefix, not the full key: the page requests it as
      // `['mapping-preview', entityId, window.fromUtc]`, and `invalidateQueries`
      // matches BY PREFIX - so any entity and window become stale.
      await queryClient.invalidateQueries({ queryKey: ['mapping-preview'] });
      showDone(t('mapping.deleteDone'));
    },
    onError: () => {
      // ⛔ The dialog closes on a failure too: leaving it open means
      // offering to press "Delete" again in response to a `409` - i.e. advising
      // to repeat what the server has just refused to do. The explanation
      // goes as a banner in the row.
      setOpened(false);
    },
  });

  const collected = collectedPointsBlockingDelete(remove.error);

  return (
    <Stack gap="xs" miw="fit-content">
      <Button
        size="xs"
        variant="subtle"
        color="statusError"
        onClick={() => {
          remove.reset();
          setOpened(true);
        }}
      >
        {t('mapping.delete')}
      </Button>

      <ConfirmModal
        opened={opened}
        title={t('mapping.deleteTitle', { field: field.sourceField })}
        text={t('mapping.deleteText')}
        consequences={[
          t('mapping.deleteConsequence', {
            target: target(field.targetRowKey, field.targetColumnCode),
          }),
          { text: t('mapping.deleteNote'), note: true },
        ]}
        verb={t('mapping.delete')}
        danger
        isPending={remove.isPending}
        onConfirm={() => remove.mutate()}
        onClose={() => setOpened(false)}
      />

      {/* ⛔ The refusal "data has already been collected under the mapping" gets its OWN banner with
          the number of points: the `ECR-INT-0409` code title is neutral and covers
          four different states, while here the person needs exactly one piece of advice -
          pause instead of deleting, and the grounds for it (how much exactly data
          would be left without an explanation). The other refusals go through the standard `ErrorAlert`.
          ⛔ Precisely a banner, not an `ErrorAlert` with its own `Error`: `problemText`
          for an error not from our API deliberately HIDES the text and shows a generic
          title, so a wrapper in `new Error(t(…))` would silently throw away both the number
          and the advice.
          ⚠ Without `onRetry`: "retry" here would mean a deletion without
          confirmation. */}
      {collected !== null ? (
        <Alert color="statusWarning" variant="light" data-testid="mapping-delete-blocked">
          <Text size="sm">{t('mapping.deleteBlocked', { points: collected })}</Text>
        </Alert>
      ) : (
        remove.error !== null && <ErrorAlert error={remove.error} />
      )}
    </Stack>
  );
}
