import type { JSX } from 'react';
import { Select } from '@mantine/core';
import type { RegistryDefinitionDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { registryRoleOptions, roleLabel } from './fieldRoles';

/** Role of an existing field in the field table: a choice when it can be edited and a role fits the type, otherwise text. */
export function FieldRoleCell({
  field,
  edited,
  onChange,
}: {
  readonly field: RegistryDefinitionDto['fields'][number];
  /** Role chosen in this session and not saved yet. */
  readonly edited: string | undefined;
  /** `undefined` - read only. */
  readonly onChange: ((fieldId: number, role: string) => void) | undefined;
}): JSX.Element {
  const value = edited ?? field.systemRole ?? '';
  const options = registryRoleOptions(field.dataType, value);
  if (onChange === undefined || options.length < 2) return <>{roleLabel(value)}</>;

  return (
    <Select
      allowDeselect={false}
      size="xs"
      aria-label={t('fieldRoles.labelFor', { field: field.code })}
      value={value}
      data={options}
      onChange={(next) => { if (next !== null) onChange(field.id, next); }}
    />
  );
}
