import { type JSX, type Ref } from 'react';
import { Button, Group, NativeSelect, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { dataTypeLabel } from '../labels';
import type { PermitTypeColumn } from '../../api/types';
import { fieldName, fieldOptions, findColumn, holderOf, sameCode, type HeaderRoleDef, type PublishedRoles } from './headerRoles';
import { MoveRoleWarning } from './MoveRoleWarning';
import { Note } from './Note';

/** A role waiting for the answer of the warning: the field it would move to (`null` - no field). */
export interface PendingMove {
  readonly roleCode: string;
  readonly to: string | null;
}

export interface RoleSlotProps {
  readonly role: HeaderRoleDef;
  readonly roles: readonly HeaderRoleDef[];
  readonly columns: readonly PermitTypeColumn[];
  readonly published: PublishedRoles | undefined;
  readonly pending: PendingMove | null;
  readonly permitCount: number;
  readonly readOnly: boolean;
  readonly selectRef: Ref<HTMLSelectElement>;
  /** The person chose a field (`null` - "Not used"). The owner decides whether a warning comes first. */
  readonly onChoose: (roleCode: string, fieldCode: string | null) => void;
  readonly onConfirm: () => void;
  readonly onCancel: () => void;
  readonly onUndo: (roleCode: string) => void;
}

const HintValue = '__hint__:';

const noField = (): string => t('permits.editor.header.none');

/** One role: its name, the selector of the field, and under it whatever needs attention. */
export function RoleSlot({ role, roles, columns, published, pending, permitCount, readOnly, selectRef, onChoose, onConfirm, onCancel, onUndo }: RoleSlotProps): JSX.Element {
  const roleName = role.name;
  const holder = holderOf(columns, role.code);
  const mine = pending !== null && sameCode(pending.roleCode, role.code) ? pending : null;
  const shown = mine === null ? (holder?.code ?? '') : (mine.to ?? '');
  const { offered, heldByOther, wrongType } = fieldOptions(columns, roles, role);
  const publishedCode = published?.[role.code];
  const publishedField = findColumn(columns, publishedCode);
  const was = publishedCode === undefined ? undefined : publishedField === undefined ? publishedCode : fieldName(publishedField);
  const toName = (code: string | null): string => {
    const column = findColumn(columns, code);
    return column === undefined ? noField() : fieldName(column);
  };
  const empty = holder === undefined && mine === null;
  const moved = mine === null && publishedCode !== undefined && !sameCode(holder?.code, publishedCode);
  const typeName = dataTypeLabel(role.dataType);

  const left = [
    wrongType.length > 0 ? t('permits.editor.header.slot.leftType', { count: wrongType.length }) : '',
    heldByOther.length > 0 ? t('permits.editor.header.slot.leftHeld', { count: heldByOther.length }) : '',
  ].filter((part) => part !== '');
  const hint =
    offered.length === 0 && holder === undefined
      ? t('permits.editor.header.slot.noFit', { type: typeName })
      : [t('permits.editor.header.slot.onlyType', { type: typeName }), ...left].join(' ');

  const data = [
    { value: '', label: role.required ? t('permits.editor.header.slot.choose') : t('permits.editor.header.slot.notUsed') },
    ...offered.map((column) => ({ value: column.code, label: t('permits.editor.header.slot.option', { name: fieldName(column), code: column.code }) })),
    // A holder of another type stays visible: the selector must not lie about what is set.
    ...(holder !== undefined && holder.dataType !== role.dataType
      ? [{ value: holder.code, label: t('permits.editor.header.slot.option', { name: fieldName(holder), code: holder.code }) }]
      : []),
    ...heldByOther.map(({ column, role: other }) => ({
      value: column.code,
      disabled: true,
      label: t('permits.editor.header.slot.optionHeld', { name: fieldName(column), code: column.code, role: other.name }),
    })),
    // The explanation stands inside the opened list as its last line, which cannot be chosen; nothing under the closed selector.
    { value: `${HintValue}${role.code}`, disabled: true, label: hint },
  ];
  return (
    <Stack gap="xs" className="ph-slot" data-role={role.code}>
      <NativeSelect
        ref={selectRef}
        label={
          <>
            {roleName}
            {role.required && <span className="ph-req"> {t('permits.editor.header.slot.required')}</span>}
          </>
        }
        data={data}
        value={shown}
        disabled={readOnly}
        error={empty ? true : undefined}
        onChange={(event) => onChoose(role.code, event.currentTarget.value === '' ? null : event.currentTarget.value)}
      />
      {empty && role.required && (
        <Note tone="error" role="alert" className="ph-note">
          {t('permits.editor.header.slot.missing', { role: roleName })}
        </Note>
      )}
      {mine !== null && (
        <MoveRoleWarning
          role={role}
          from={was === undefined ? noField() : was}
          to={toName(mine.to)}
          permitCount={permitCount}
          onConfirm={onConfirm}
          onCancel={onCancel}
        />
      )}
      {moved && was !== undefined && (
        <Note tone="warning" role="status" className="ph-note">
          <Group justify="space-between" wrap="nowrap" gap="xs">
            <Text size="sm">{t('permits.editor.header.slot.was', { from: was })}</Text>
            <Button
              size="xs"
              variant="default"
              className="ph-more"
              aria-label={t('permits.editor.header.slot.undoAria', { role: roleName, from: was })}
              onClick={() => onUndo(role.code)}
            >
              {t('permits.editor.header.slot.undo')}
            </Button>
          </Group>
        </Note>
      )}
    </Stack>
  );
}
