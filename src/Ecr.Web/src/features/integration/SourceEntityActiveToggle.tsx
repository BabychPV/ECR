import { useState, type JSX } from 'react';
import { Badge, Button } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { setSourceEntityActive, SourceEntitiesQueryKey } from './sourceEntityApi';
import { sourceEntityLabel } from './sourceEntityKind';

/**
 * Вмикання й вимикання ОКРЕМОЇ сутності збору (fx-source-entity-active-toggle; людина 16.12 — замість правки бази).
 *
 * ⚠ Сутність, з якої читає потік зовнішнього розрахунку (`calcLabel`), вимикається лише після підтвердження з НАЗВОЮ
 * розрахунку: він не отримуватиме нових даних, доки сутність не ввімкнуть. Решта — одразу: дія зворотна.
 */
export function SourceEntityActiveToggle({
  entity,
  calcLabel,
  compact = true,
}: {
  readonly entity: SourceEntityStatus;
  /** Розрахунок, що читає цю сутність; `null` — не читає жоден. */
  readonly calcLabel: string | null;
  /** Мала кнопка рядка таблиці (xs); false — типова кнопка шапки сторінки. */
  readonly compact?: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const label = sourceEntityLabel(entity);
  // Рядок таблиці — мала кнопка шкали; шапка сторінки — типова (як «Read now» поруч).
  const sizeProps = compact ? ({ size: 'xs' } as const) : {};
  const toggle = useMutation({
    mutationFn: (isActive: boolean) => setSourceEntityActive(entity.id, isActive),
    onSuccess: (saved) => {
      setConfirming(false);
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      notifications.show({
        message: t(saved.isActive ? 'sources.entityActive.activated' : 'sources.entityActive.deactivated', { entity: label }),
      });
    },
  });

  const toggleLoading = usePendingLoading(toggle.isPending);

  return (
    <>
      <Button
        {...sizeProps}
        variant="default"
        loading={toggleLoading}
        onClick={() => (entity.isActive && calcLabel !== null ? setConfirming(true) : toggle.mutate(!entity.isActive))}
        data-entity-active-toggle={entity.code}
      >
        {entity.isActive ? t('sources.entityActive.deactivate') : t('sources.entityActive.activate')}
      </Button>
      <ConfirmModal
        opened={confirming}
        title={t('sources.entityActive.confirmTitle', { entity: label })}
        text={t('sources.entityActive.confirmCalc', { calc: calcLabel ?? '' })}
        verb={t('sources.entityActive.deactivate')}
        isPending={toggle.isPending}
        onConfirm={() => toggle.mutate(false)}
        onClose={() => setConfirming(false)}
      />
    </>
  );
}

/** Сірий чип «Вимкнено» поруч із назвою сутності (той самий текст, що й у картці з'єднання). */
export function InactiveEntityChip({ code }: { readonly code: string }): JSX.Element {
  return (
    <Badge size="xs" variant="outline" color="gray" tt="none" style={{ flexShrink: 0 }} data-entity-inactive={code}>
      {t('sources.inactive')}
    </Badge>
  );
}
