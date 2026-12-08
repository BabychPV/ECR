import { useId, useState, type JSX } from 'react';
import { Button, Group, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { renameMethodology } from './api';

/** Найбільша довжина назви — та сама межа, що й на сервері (`Methodology.MaxNameLength`). */
export const MethodologyNameMaxLength = 200;

/** Методологія, яку перейменовують: id, код і поточна назва (як у переліку). */
export interface RenameTarget {
  readonly id: number;
  readonly code: string;
  readonly name: string;
}

/**
 * Діалог «Rename» методології (ms-rename, рішення людини 08.12): одна назва на всі мови інтерфейсу.
 *
 * ⚠ Підпис і поле — на одній лінії; фокус — у полі. Enter = Save дає сама оболонка (`ResizableModal` → `submitOnEnter`:
 * головна кнопка діалогу), Esc = Cancel — `Modal` закривається сам.
 * Порожня назва дозволена: сервер повертає назвою код (перелік тоді показує код один раз).
 *
 * ⛔ B145b (як у перейменуванні шаблону): «Save» діалогу, що вже закрився (~200 мс у DOM), і запит у польоті
 * не перейменовують удруге.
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
      {/* ⚠ Форма монтується наново для кожної методології: чернетка стартує з її поточної назви. */}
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
