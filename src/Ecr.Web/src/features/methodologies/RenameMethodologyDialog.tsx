import { useId, useState, type JSX } from 'react';
import { Button, Group, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { renameMethodology } from './api';

/** Maximum name length — the same limit as on the server (`Methodology.MaxNameLength`). */
export const MethodologyNameMaxLength = 200;

/** The methodology being renamed: id, code and current name (as in the list). */
export interface RenameTarget {
  readonly id: number;
  readonly code: string;
  readonly name: string;
}

/**
 * The "Rename" dialog of a methodology (ms-rename, human decision 08.12): one name for all interface languages.
 *
 * ⚠ The label and the field are on one line; focus is in the field. Enter = Save is given by the shell itself (`ResizableModal` → `submitOnEnter`:
 * the dialog's main button), Esc = Cancel — `Modal` closes by itself.
 * An empty name is allowed: the server returns the code as the name (the list then shows the code once).
 *
 * ⛔ B145b (as in template renaming): "Save" of a dialog that has already closed (~200 ms in the DOM), and a request in flight
 * do not rename a second time.
 */
export function RenameMethodologyDialog({
  target,
  onClose,
}: {
  readonly target: RenameTarget | null;
  readonly onClose: () => void;
}): JSX.Element {
  const opened = target !== null;
  return (
    <ResizableModal sizeKey="methodology.rename" opened={opened} onClose={onClose} title={t('methodologies.renameTitle')}>
      {/* ⚠ The form is mounted anew for each methodology: the draft starts from its current name. */}
      {target !== null && <RenameForm key={target.id} target={target} opened={opened} onClose={onClose} />}
    </ResizableModal>
  );
}

function RenameForm({
  target,
  opened,
  onClose,
}: {
  readonly target: RenameTarget;
  readonly opened: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const inputId = useId();
  const labelId = useId();
  const [name, setName] = useState(target.name === target.code ? '' : target.name);

  const rename = useMutation({
    mutationFn: () => renameMethodology(target.id, { name: name.trim() }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.methodologies.list() });
      showDone(t('methodologies.renamed'));
      onClose();
    },
    onError: showApiError,
  });
  const saving = usePendingLoading(rename.isPending);

  const save = (): void => {
    if (!opened || rename.isPending) return;
    rename.mutate();
  };

  return (
    <Stack gap="sm">
      <Group gap="sm" wrap="nowrap" align="center">
        <Text component="label" id={labelId} htmlFor={inputId} size="sm" fw={500}>
          {t('methodologies.name')}
        </Text>
        <TextInput
          id={inputId}
          aria-labelledby={labelId}
          flex={1}
          value={name}
          maxLength={MethodologyNameMaxLength}
          placeholder={target.code}
          onChange={(event) => setName(event.currentTarget.value)}
          data-autofocus
          data-testid="methodology-rename-input"
        />
      </Group>
      <Text size="xs" c="dimmed">
        {t('methodologies.renameHint', { code: target.code })}
      </Text>
      <Group justify="flex-end" gap="xs">
        <Button variant="default" onClick={onClose} data-testid="methodology-rename-cancel">
          {t('common.cancel')}
        </Button>
        <Button loading={saving} onClick={save} data-testid="methodology-rename-save">
          {t('common.save')}
        </Button>
      </Group>
    </Stack>
  );
}
