import type { JSX } from 'react';
import type { PermitType } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { pickName } from './names';

/**
 * Confirmation "Open a new version" (mockup `new-version`; Permits, PM-08c): from a published
 * type a draft of the next version is opened.
 *
 * ⚠ Not a dangerous action (`danger={false}`): the published version does not change, and permits keep
 * working with it until the draft is published.
 */
export interface NewVersionConfirmProps {
  readonly opened: boolean;
  readonly type: PermitType;
  readonly isPending?: boolean | undefined;
  readonly onConfirm: () => void;
  readonly onClose: () => void;
}

export function NewVersionConfirm({
  opened,
  type,
  isPending,
  onConfirm,
  onClose,
}: NewVersionConfirmProps): JSX.Element {
  const published = type.version;

  return (
    <ConfirmModal
      opened={opened}
      title={t('permits.editor.dialogs.newVersion.title', { name: pickName(type.nameL10n) })}
      verb={t('permits.editor.dialogs.newVersion.verb')}
      danger={false}
      consequences={[
        t('permits.editor.dialogs.newVersion.draft', { next: published + 1, published }),
        { text: t('permits.editor.dialogs.newVersion.keep', { published }), note: true },
      ]}
      isPending={isPending}
      onConfirm={onConfirm}
      onClose={onClose}
    />
  );
}
