import { useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import type { MethodologyDraftVersionDto } from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { deleteMethodologyVersion } from '@/features/methodologies/api';
import { mayDeleteVersion } from '@/features/methodologies/versionDeletion';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';

interface DeleteVersionActionArgs {
  readonly methodologyId: number;

  /** Whether the session has the `Calculation.EditFormula` permission. */
  readonly allowed: boolean;
}

interface DeleteVersionAction {
  /** The button for a version row; `null` if the version cannot be deleted. */
  readonly triggerFor: (version: MethodologyDraftVersionDto) => JSX.Element | null;

  /** The confirmation is one per screen, not per row. */
  readonly dialog: JSX.Element;

  /** The failure banner; `null` if there was no failure. */
  readonly refusal: JSX.Element | null;
}

/**
 * "Delete draft" of a methodology version (`BE-25`).
 *
 * ⚠ The same split as `useDeleteDocumentAction`: the button is in the row,
 * the failure is a banner on the page. `ConfirmModal` has no room for a banner: its
 * `text` is wrapped in `<p>`, while `Alert` is a `<div>`.
 */
export function useDeleteVersionAction({
  methodologyId,
  allowed,
}: DeleteVersionActionArgs): DeleteVersionAction {
  const queryClient = useQueryClient();
  const [target, setTarget] = useState<MethodologyDraftVersionDto | null>(null);
  const [opened, setOpened] = useState(false);

  const versionsKey = queryKeys.methodologies.versionsOf(methodologyId);

  const remove = useMutation({
    mutationFn: (version: MethodologyDraftVersionDto) =>
      deleteMethodologyVersion(methodologyId, version.id),
    onSuccess: async (_, version) => {
      setOpened(false);
      await queryClient.invalidateQueries({ queryKey: versionsKey });
      showDone(t('methodologies.versionDeleted', { version: version.versionNumber }));
    },
    onError: async () => {
      setOpened(false);

      // ⚠ The failure could have happened because the version state changed behind the back
      // (published from another tab): the reread list will hide the button.
      await queryClient.invalidateQueries({ queryKey: versionsKey });
    },
  });

  const triggerFor = (version: MethodologyDraftVersionDto): JSX.Element | null =>
    mayDeleteVersion(version, allowed) ? (
      <Button
        size="xs"
        variant="subtle"
        color="statusError"
        onClick={() => {
          remove.reset();
          setTarget(version);
          setOpened(true);
        }}
      >
        {t('methodologies.deleteVersion')}
      </Button>
    ) : null;

  const versionNumber = target?.versionNumber ?? '';

  const dialog = (
    <ConfirmModal
      opened={opened}
      title={t('methodologies.deleteVersionTitle', { version: versionNumber })}
      text={t('methodologies.deleteVersionText')}
      verb={t('methodologies.deleteVersion')}
      danger
      isPending={remove.isPending}
      onConfirm={() => {
        if (target !== null) remove.mutate(target);
      }}
      onClose={() => setOpened(false)}
    />
  );

  // ⚠ The failure is a standard `ErrorAlert`, as everywhere. The reason (`versionNotDraft`
  // / `versionUsedInCalculations`) is put by the server in `detail`, assembled from
  // the catalog by `messageKey`; the code title `ECR-CALC-0409` is neutral
  // ("Conflicting methodology state", `b0f4cacd`), so the own banner that
  // hid the former "second pair of eyes" is no longer needed.
  //
  // ⚠ Without `onRetry`: "retry" would mean a deletion without confirmation.
  const refusal = remove.error === null ? null : <ErrorAlert error={remove.error} />;

  return { triggerFor, dialog, refusal };
}
