import { useId, type JSX, type Ref } from 'react';
import { Group, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { PermitTypeColumn } from '../../api/types';
import { DisabledReasonButton } from './DisabledReasonButton';
import { holderOf, missingRoles, movedRoles, type HeaderRoleDef, type HeaderRoleGroup, type PublishedRoles } from './headerRoles';
import { RoleSlot, type PendingMove } from './RoleSlot';

export interface RolesStripProps {
  readonly columns: readonly PermitTypeColumn[];
  readonly roles: readonly HeaderRoleDef[];
  readonly groups: readonly HeaderRoleGroup[];
  readonly published: PublishedRoles | undefined;
  readonly pending: PendingMove | null;
  readonly permitCount: number;
  readonly readOnly: boolean;
  /** The strip was opened by the person (it also opens itself while something needs attention). */
  readonly open: boolean;
  /** Groups the person opened. */
  readonly openGroups: readonly string[];
  readonly onToggle: () => void;
  readonly onToggleGroup: (code: string) => void;
  readonly selectRef: (roleCode: string) => Ref<HTMLSelectElement>;
  readonly onChoose: (roleCode: string, fieldCode: string | null) => void;
  readonly onConfirm: () => void;
  readonly onCancel: () => void;
  readonly onUndo: (roleCode: string) => void;
}

/**
 * "What the system uses": closed - one line with a count and "Edit"; open - one selector per role, the roles of a
 * group under a folded part. It opens by itself while a required role is empty, a role has moved, or a warning waits.
 */
export function RolesStrip(props: RolesStripProps): JSX.Element {
  const { columns, roles, groups, published, pending, readOnly, open, openGroups } = props;
  const main = roles.filter((role) => role.group === undefined || !groups.some((group) => group.code === role.group));
  const set = main.filter((role) => holderOf(columns, role.code) !== undefined).length;
  const needy = new Set([...missingRoles(columns, roles), ...movedRoles(columns, roles, published)].map((role) => role.code));
  if (pending !== null) needy.add(pending.roleCode);
  const attention = needy.size > 0;
  const shown = open || attention;
  const bodyId = useId();
  const toggleReason = readOnly ? t('permits.editor.header.strip.readOnlyReason') : attention ? t('permits.editor.header.strip.attentionReason') : '';

  const slot = (role: HeaderRoleDef): JSX.Element => (
    <RoleSlot
      key={role.code}
      role={role}
      roles={roles}
      columns={columns}
      published={published}
      pending={pending}
      permitCount={props.permitCount}
      readOnly={readOnly}
      selectRef={props.selectRef(role.code)}
      onChoose={props.onChoose}
      onConfirm={props.onConfirm}
      onCancel={props.onCancel}
      onUndo={props.onUndo}
    />
  );

  return (
    <section className="ph-strip" aria-label={t('permits.editor.header.strip.aria')}>
      <Group justify="space-between" align="flex-start" wrap="nowrap">
        <div>
          <Text size="sm" component="div">
            <b>{t('permits.editor.header.strip.title')}</b> {t('permits.editor.header.strip.count', { set, total: main.length })}
          </Text>
          {shown && (
            <Text size="sm" c="dimmed">
              {t('permits.editor.header.strip.hint')}
            </Text>
          )}
        </div>
        <DisabledReasonButton
          onClick={props.onToggle}
          reason={toggleReason}
          ariaExpanded={shown}
          ariaLabel={t(shown ? 'permits.editor.header.strip.doneAria' : 'permits.editor.header.strip.editAria')}
        >
          {t(shown ? 'permits.editor.header.strip.done' : 'permits.editor.header.strip.edit')}
        </DisabledReasonButton>
      </Group>
      {shown && (
        <Stack gap="sm" id={bodyId}>
          <div className="ph-slots">{main.map(slot)}</div>
          {groups.map((group) => {
            const members = roles.filter((role) => role.group === group.code);
            if (members.length === 0) return null;
            const used = members.filter((role) => holderOf(columns, role.code) !== undefined).length;
            const isOpen = openGroups.includes(group.code) || members.some((role) => needy.has(role.code));
            return (
              <details
                key={group.code}
                open={isOpen}
                onToggle={(event) => {
                  if (event.currentTarget.open !== isOpen) props.onToggleGroup(group.code);
                }}
              >
                <summary>{t(group.titleKey, { used, total: members.length })}</summary>
                {group.noteKey !== undefined && (
                  <Text size="sm" c="dimmed" my={6}>
                    {t(group.noteKey)}
                  </Text>
                )}
                {isOpen && <div className="ph-slots">{members.map(slot)}</div>}
              </details>
            );
          })}
        </Stack>
      )}
    </section>
  );
}
