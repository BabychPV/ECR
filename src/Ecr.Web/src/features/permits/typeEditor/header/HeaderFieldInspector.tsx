import type { JSX } from 'react';
import { ActionIcon, Button, Select, Stack, Switch, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { PermitTypeColumn } from '../../api/types';
import { dataTypeLabel } from '../labels';
import { fieldName, roleOf, type HeaderRoleDef } from './headerRoles';
import { headerTypeOptions } from './headerTypes';

export interface HeaderFieldInspectorProps {
  readonly column: PermitTypeColumn;
  readonly roles: readonly HeaderRoleDef[];
  readonly readOnly: boolean;
  /** The line under "Type"; without it, or with `null`, there is no line. */
  readonly typeHint?: string | null | undefined;
  readonly onChange: (next: PermitTypeColumn) => void;
  readonly onClose: () => void;
  /** "Change role": the owner opens the strip and moves focus to the selector of the role. */
  readonly onChangeRole: (roleCode: string) => void;
  readonly onRemove?: (() => void) | undefined;
  readonly onRetype?: ((dataType: string) => void) | undefined;
}

/**
 * Inspector of a header field: name, code, type, required, and the role it is used as. A role is not changed here
 * (a role moves from the strip, where the warning stands): the button leads there.
 */
export function HeaderFieldInspector({ column, roles, readOnly, typeHint, onChange, onClose, onChangeRole, onRemove, onRetype }: HeaderFieldInspectorProps): JSX.Element {
  const role = roleOf(roles, column);
  const hint = typeHint ?? null;
  const requiredReason = column.key ? t('permits.editor.header.inspector.requiredKeyReason') : '';
  return (
    <aside className="ph-aside" aria-label={t('permits.editor.header.inspector.aria')} data-testid="header-field-inspector">
      <div className="ph-aside-h">
        <h2 title={fieldName(column)}>{fieldName(column)}</h2>
        <ActionIcon variant="subtle" color="gray" aria-label={t('permits.editor.header.inspector.close')} onClick={onClose}>
          <span aria-hidden="true">×</span>
        </ActionIcon>
      </div>
      <Stack gap="md" className="ph-aside-b">
        {readOnly && (
          <Text size="sm" c="dimmed">
            {t('permits.editor.header.inspector.readOnly')}
          </Text>
        )}
        <TextInput
          label={t('permits.editor.header.inspector.name')}
          value={column.nameL10n['en'] ?? ''}
          disabled={readOnly}
          onChange={(event) => onChange({ ...column, nameL10n: { ...column.nameL10n, en: event.currentTarget.value } })}
        />
        <div>
          <Text size="sm" fw={500}>
            {t('permits.editor.header.inspector.code')}
          </Text>
          <Text className="ph-mono" size="sm">
            {column.code}
          </Text>
          <Text size="xs" c="dimmed">
            {t('permits.editor.header.inspector.codeHint')}
          </Text>
        </div>
        {onRetype === undefined || readOnly ? (
          <div>
            <Text size="sm" fw={500}>
              {t('permits.editor.header.inspector.type')}
            </Text>
            <Text size="sm">{dataTypeLabel(column.dataType)}</Text>
            {hint !== null && (
              <Text size="xs" c="dimmed">
                {hint}
              </Text>
            )}
          </div>
        ) : (
          <Select
            label={t('permits.editor.header.inspector.type')}
            {...(hint === null ? {} : { description: hint })}
            inputWrapperOrder={['label', 'input', 'description']}
            data={headerTypeOptions()}
            value={column.dataType}
            allowDeselect={false}
            onChange={(value) => {
              if (value !== null && value !== column.dataType) onRetype(value);
            }}
          />
        )}
        <div>
          <Switch
            label={t('permits.editor.header.inspector.required')}
            {...(requiredReason === '' ? {} : { description: requiredReason })}
            checked={column.required || column.key}
            readOnly={column.key}
            disabled={readOnly}
            onChange={(event) => {
              if (!column.key) onChange({ ...column, required: event.currentTarget.checked });
            }}
          />
        </div>
        <div>
          <Text size="sm" fw={500}>
            {t('permits.editor.header.inspector.usedAs')}
          </Text>
          <Text size="sm">{role === undefined ? t('permits.editor.header.inspector.noRole') : role.name}</Text>
          {role === undefined ? (
            <Text size="xs" c="dimmed">
              {t('permits.editor.header.inspector.noRoleHint')}
            </Text>
          ) : (
            <Button size="xs" variant="default" mt="xs" onClick={() => onChangeRole(role.code)}>
              {t('permits.editor.header.inspector.changeRole')}
            </Button>
          )}
        </div>
        {onRemove !== undefined && !readOnly && (
          <div>
            <Button size="xs" variant="default" onClick={onRemove}>
              {t('permits.editor.header.inspector.remove')}
            </Button>
          </div>
        )}
      </Stack>
    </aside>
  );
}
