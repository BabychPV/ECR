import type { JSX } from 'react';
import { Button, Group, Modal, Stack, Text } from '@mantine/core';
import type { PermitType } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { draftOf, validateForPublish } from '../draftModel';
import { HeaderPublishImpact } from '../header/HeaderPublishImpact';
import { headerRoleDefs, publishedRolesOf } from '../header/headerRoleDefs';
import { canPublishHeader } from '../header/headerRoles';
import { problemText } from '../problemText';
import { pickName } from './names';

/** Minimum length of the publish reason: mirror of the server (`PermitTypeDefinitionValidator.MinReasonLength`). */
export const MinPublishReasonLength = 10;

/**
 * The «Publish “<name>” vN?» dialog (mockup `publish-type`; Permits, PM-08c).
 *
 * A header without a required role, or with a required field no permit form fills — the reasons, and nothing to publish.
 * Otherwise two states: a type without tables — a refusal dialog «Add a table before publishing» with the action
 * «Add table…» (`onAddTable`); otherwise — a change reason of at least 10 characters (`ReasonModal`).
 *
 * ⚠ `permitCount` is optional: `PermitTypeDto` does not carry the permit count (it exists only in the
 * list row). Not passed — the sentence about existing permits is not shown at all, rather than «0».
 * ⛔ The version in the title is the future one (`draftVersion ?? version`): the draft is being published, not the already
 * published one.
 */
export interface PublishTypeDialogProps {
  readonly opened: boolean;
  readonly type: PermitType;
  readonly permitCount?: number | undefined;
  readonly isPending?: boolean | undefined;
  readonly onSubmit: (reason: string) => void;

  /** Only for the «no tables» refusal: open the «Add a table» wizard. */
  readonly onAddTable?: (() => void) | undefined;
  readonly onClose: () => void;
}

export function PublishTypeDialog({
  opened,
  type,
  permitCount,
  isPending,
  onSubmit,
  onAddTable,
  onClose,
}: PublishTypeDialogProps): JSX.Element {
  const name = pickName(type.nameL10n);
  // The «no tables» branch renders a simple Modal; the reason branch — ReasonModal, which restores focus itself.
  const roles = headerRoleDefs(type.headerRoles);
  const unfilled = validateForPublish(draftOf(type), type.headerRoles).filter((problem) => problem.messageKey.endsWith('.headerRequiredWithoutRole'));
  const headerBlocked = !canPublishHeader(type.headerFields, roles) || unfilled.length > 0;
  useRestoreFocus(opened && (type.tables.length === 0 || headerBlocked));
  const impact = (
    <HeaderPublishImpact
      columns={type.headerFields}
      roles={roles}
      published={publishedRolesOf(type.headerRoles)}
      permitCount={permitCount ?? 0}
      alsoBlocked={unfilled.map(problemText)}
    />
  );

  if (type.tables.length === 0) {
    return (
      <Modal opened={opened} onClose={onClose} title={t('permits.editor.dialogs.publish.blockedTitle')}>
        <Stack gap="md">
          <Text size="sm">{t('permits.editor.dialogs.publish.blockedText')}</Text>
          <Group justify="flex-end" gap="xs">
            <Button variant="default" onClick={onClose} data-autofocus>
              {t('common.cancel')}
            </Button>
            {onAddTable === undefined ? null : (
              <Button variant="filled" onClick={onAddTable}>
                {t('permits.editor.dialogs.publish.addTable')}
              </Button>
            )}
          </Group>
        </Stack>
      </Modal>
    );
  }

  const version = type.draftVersion ?? type.version;
  if (headerBlocked) {
    return (
      <Modal opened={opened} onClose={onClose} title={t('permits.editor.dialogs.publish.title', { name, version })}>
        <Stack gap="md">
          {impact}
          <Group justify="flex-end" gap="xs">
            <Button onClick={onClose} data-autofocus>
              {t('common.close')}
            </Button>
          </Group>
        </Stack>
      </Modal>
    );
  }

  const description =
    permitCount === undefined
      ? undefined
      : permitCount > 0
        ? t('permits.editor.dialogs.publish.usedBy', { count: permitCount })
        : t('permits.editor.dialogs.publish.unused');

  return (
    <ReasonModal
      opened={opened}
      title={t('permits.editor.dialogs.publish.title', { name, version })}
      label={t('permits.editor.dialogs.publish.reason')}
      description={description}
      confirmLabel={t('permits.editor.dialogs.publish.verb')}
      minLength={MinPublishReasonLength}
      isPending={isPending}
      onConfirm={onSubmit}
      onClose={onClose}
    >
      {impact}
    </ReasonModal>
  );
}
