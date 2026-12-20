import { useState, type JSX } from 'react';
import { Button, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { CreateTemplateVersionRequest, VersionIdResponse } from '@/api/types';
import { DialogFooter, fieldProblem, FormModal } from '@/shared/ui/FormModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/**
 * The "New version" dialog for one template.
 *
 * ⛔ Extracted from `TemplatesPage` (`U-19`), because the template card now offers the same action. Two
 * copies of the mutation would diverge with the first edit — and the
 * divergence here is not cosmetic: `cloneFrom` decides which version the structure
 * is taken from, and a copy with another rule would silently clone the wrong thing.
 *
 * ⚠ `templateId === null` — the dialog is closed. One value instead of the pair
 * `opened` + `templateId`: an open dialog without a template makes no sense.
 *
 * ⚠ `cloneFrom` — the latest template version or `null` if there are no versions yet;
 * it is computed by whoever opens the dialog, because it already holds the list.
 */
export function NewTemplateVersionModal({
  templateId,
  cloneFrom,
  onClose,
}: {
  templateId: number | null;
  cloneFrom: number | null;
  onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [versionNumber, setVersionNumber] = useState('');
  // ✎ AC-2 (tester 06.12, B-03): a refusal about the entered value — under the field, not as a toast over the label.
  const [fieldError, setFieldError] = useState<string | null>(null);

  const createVersion = useMutation({
    mutationFn: (target: { templateId: number; cloneFrom: number | null }) =>
      apiFetch<VersionIdResponse>(`/api/v1/templates/${target.templateId}/versions`, {
        method: 'POST',
        body: JSON.stringify({
          versionNumber: versionNumber.trim(),
          cloneFromVersionId: target.cloneFrom,
        } satisfies CreateTemplateVersionRequest),
      }),
    onSuccess: async (_result, target) => {
      await queryClient.invalidateQueries({
        queryKey: queryKeys.templates.versionsOf(target.templateId),
      });
      // ⛔ L9-23: and the batch list of `/admin/templates` (`versionsBatch`) — a separate key, it does not fall under
      // `versionsOf`; the modal opens from the template card too, where `TemplatesPage`
      // has no `onClose` reset of its own.
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsBatch() });
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.list() });
      onClose();
      setVersionNumber('');
      // LOW: "created from the latest" — only when there was a previous version to clone from.
      showDone(t(target.cloneFrom === null ? 'templates.versionCreatedEmpty' : 'templates.versionCreated'));
    },
    onError: (error) => {
      const problem = fieldProblem(error);
      if (problem === null) showApiError(error);
      else setFieldError(problem.message);
    },
  });

  return (
    <FormModal opened={templateId !== null} onClose={onClose} title={t('templates.newVersion')}>
      <TextInput
        label={t('templates.versionNumber')}
        description={t('templates.versionNumberHint')}
        value={versionNumber}
        error={fieldError}
        onChange={(event) => {
          setVersionNumber(event.currentTarget.value);
          setFieldError(null);
        }}
        data-autofocus
      />

      <DialogFooter mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <Button
          data-dialog-primary
          disabled={versionNumber.trim().length === 0}
          loading={createVersion.isPending}
          onClick={() => {
            if (templateId !== null) {
              createVersion.mutate({ templateId, cloneFrom });
            }
          }}
        >
          {t('common.save')}
        </Button>
      </DialogFooter>
    </FormModal>
  );
}
