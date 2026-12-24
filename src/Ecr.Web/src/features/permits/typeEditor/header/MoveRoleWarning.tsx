import { useEffect, useRef, type JSX, type KeyboardEvent } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { HeaderRoleDef } from './headerRoles';
import { Note } from './Note';

export interface MoveRoleWarningProps {
  readonly role: HeaderRoleDef;
  /** Name of the field that held the role in the published version (or the "no field" text). */
  readonly from: string;
  /** Name of the field that gets it (or the "no field" text). */
  readonly to: string;
  /** Permits of the type. */
  readonly permitCount: number;
  readonly onConfirm: () => void;
  readonly onCancel: () => void;
}

/** The sentences of the warning: first which field the role moves to, then what changes after publishing. */
export function moveSentences(role: HeaderRoleDef, from: string, to: string, permitCount: number): string[] {
  const params = { role: t(role.nameKey), from, to, count: permitCount };
  const impact = role.impactKeys !== undefined && role.impactKeys.length > 0 ? role.impactKeys : ['permits.editor.header.move.default'];
  return [t('permits.editor.header.move.one', params), ...impact.map((key) => t(key, params))];
}

/**
 * What changes after publishing when a role moves. It stands under the selector of the role. Focus goes to
 * "Move role" when it appears; Enter (outside a button) moves the role, Escape cancels; the owner of the warning
 * returns focus to the selector.
 */
export function MoveRoleWarning({ role, from, to, permitCount, onConfirm, onCancel }: MoveRoleWarningProps): JSX.Element {
  const confirm = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    confirm.current?.focus({ preventScroll: true });
  }, []);
  const onKey = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onCancel();
    } else if (event.key === 'Enter' && !(event.target instanceof HTMLButtonElement)) {
      event.preventDefault();
      onConfirm();
    }
  };
  return (
    <Note tone="warning" role="alert" ariaLabel={t('permits.editor.header.move.aria', { role: t(role.nameKey) })} className="ph-warn" onKeyDown={onKey}>
      <Stack gap="xs">
        {moveSentences(role, from, to, permitCount).map((line, index) => (
          <Text key={index} size="sm">
            {line}
          </Text>
        ))}
        <Group gap="xs">
          <Button ref={confirm} size="xs" onClick={onConfirm}>
            {t('permits.editor.header.move.confirm')}
          </Button>
          <Button size="xs" variant="default" onClick={onCancel}>
            {t('permits.editor.header.move.cancel')}
          </Button>
        </Group>
      </Stack>
    </Note>
  );
}
