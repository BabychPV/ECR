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
 * Enabling and disabling a SINGLE collection entity (fx-source-entity-active-toggle; human 16.12 — instead of editing the database).
 *
 * ⚠ An entity from which an external calculation stream reads (`calcLabel`) is disabled only after a confirmation with the calculation
 * NAME: it will receive no new data until the entity is enabled. The rest — at once: the action is reversible.
 */
export function SourceEntityActiveToggle({
  entity,
  calcLabel,
  compact = true,
}: {
  readonly entity: SourceEntityStatus;
  /** The calculation that reads this entity; `null` — none reads. */
  readonly calcLabel: string | null;
  /** A small table row button (xs); false — the default page header button. */
  readonly compact?: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const label = sourceEntityLabel(entity);
  // A table row — a small scale button; the page header — the default (like "Read now" next to it).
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

/** A grey "Disabled" chip next to the entity name (the same text as in the connection card). */
export function InactiveEntityChip({ code }: { readonly code: string }): JSX.Element {
  return (
    <Badge size="xs" variant="outline" color="gray" tt="none" style={{ flexShrink: 0 }} data-entity-inactive={code}>
      {t('sources.inactive')}
    </Badge>
  );
}
