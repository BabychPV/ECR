import type { JSX } from 'react';
import { Button, Checkbox, Group, Paper, Select, Stack, Text, TextInput } from '@mantine/core';
import type { RegistryDefinitionDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import {
  EditableFieldDataTypes,
  NumericFieldTypes,
  hasFieldName,
  type FieldDataType,
  type FieldDraft,
} from './definition';
import { registryRoleOptions } from './fieldRoles';
import { CompositionFieldOptions } from './rc816/CompositionFieldOptions';

/** What the value type means — as literals, so the catalog guard sees every key. */
function typeHint(dataType: FieldDataType): string {
  switch (dataType) {
    case 'String':
      return t('registries.fieldForm.type.String');
    case 'Int':
      return t('registries.fieldForm.type.Int');
    case 'Decimal':
      return t('registries.fieldForm.type.Decimal');
    case 'Bool':
      return t('registries.fieldForm.type.Bool');
    case 'Date':
      return t('registries.fieldForm.type.Date');
    case 'Lookup':
      return t('registries.fieldForm.type.Lookup');
    case 'Unit':
      return t('registries.fieldForm.type.Unit');
  }
}

/**
 * The form of a NEW registry field (`FR-8.3`, `FR-8.12`): each property is a separate labelled
 * control with a "what is this" hint, not a table cell.
 *
 * ⚠ Only what is in `RegistryFieldSaveDto`: code, name, type, required, key, link
 * target, unit, composition. Row size, precision and default value are not in the model —
 * so they are not in the form either.
 *
 * ⚠ "Required" is active only when the registry has no live entries (`mayBeRequired`): otherwise
 * the server will reject the save (`newFieldsMayBeRequired`), and the form explains this before the press.
 * A state from a draft (`isRequired` already set) stays switchable off, so that it can be cleared.
 */
export function RegistryFieldForm({
  definition,
  draft,
  index,
  otherNew,
  canEdit,
  mayBeRequired,
  registryOptions,
  unitOptions,
  levelOptions = [],
  linkOnly = false,
  onChange,
  onRemove,
}: {
  readonly definition: RegistryDefinitionDto;
  readonly draft: FieldDraft;
  readonly index: number;
  readonly otherNew: readonly FieldDraft[];
  readonly canEdit: boolean;
  readonly mayBeRequired: boolean;
  readonly registryOptions: readonly { value: string; label: string }[];
  readonly unitOptions: readonly { value: string; label: string }[];
  /** Levels of a hierarchical registry; empty - the registry is flat, there is no level choice. */
  readonly levelOptions?: readonly { value: string; label: string }[];
  /** The form of a new relation: the type is a link and there is nothing to choose. */
  readonly linkOnly?: boolean;
  readonly onChange: (field: FieldDraft) => void;
  readonly onRemove: () => void;
}): JSX.Element {
  const isLookup = draft.dataType === 'Lookup';
  const isNumeric = NumericFieldTypes.includes(draft.dataType);
  const requiredLocked = !mayBeRequired;

  return (
    <Paper withBorder p="sm" radius="sm" data-focus-row="" data-registry-field-form="">
      <Stack gap="xs">
        <Group justify="space-between" align="center">
          <Text fw={600} size="sm">
            {linkOnly ? t('registries.newRelation') : t('registries.fieldForm.title')}
          </Text>
          <Button
            size="xs"
            variant="subtle"
            color="statusError"
            disabled={!canEdit}
            // ⚠ The "Remove" buttons are identical in every form — the name carries the field code.
            aria-label={`${t('registries.removeField')}: ${draft.code || String(index + 1)}`}
            onClick={onRemove}
          >
            {t('registries.removeField')}
          </Button>
        </Group>

        <TextInput
          label={t('registries.code')}
          description={t('registries.fieldForm.codeHint')}
          disabled={!canEdit}
          value={draft.code}
          error={canEdit && draft.code.trim() === '' ? t('registries.fieldForm.errCode') : undefined}
          onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
        />

        <TextInput
          label={t('registries.name')}
          description={t('registries.fieldForm.nameHint')}
          disabled={!canEdit}
          value={draft.name}
          placeholder={localized({ values: draft.otherNames ?? null })}
          error={canEdit && !hasFieldName(draft) ? t('registries.fieldForm.errName') : undefined}
          onChange={(event) => onChange({ ...draft, name: event.currentTarget.value })}
        />

        {!linkOnly && (
          <Select
            allowDeselect={false}
            label={t('registries.dataType')}
            description={typeHint(draft.dataType)}
            disabled={!canEdit}
            value={draft.dataType}
            data={[...EditableFieldDataTypes]}
            onChange={(next) => {
              if (next === null) return;
              const dataType = next as FieldDataType;
              onChange({
                ...draft,
                dataType,
                lookupRegistryDefId: dataType === 'Lookup' ? draft.lookupRegistryDefId : null,
                unitId: NumericFieldTypes.includes(dataType) ? draft.unitId : null,
                // A role that does not fit the new type is dropped at once: the form no longer offers it.
                systemRole: registryRoleOptions(dataType, '').some((option) => option.value === draft.systemRole) ? draft.systemRole : '',
              });
            }}
          />
        )}

        {isLookup && (
          <>
            <Select
              allowDeselect={false}
              label={t('registries.lookup')}
              description={t('registries.fieldForm.lookupHint')}
              disabled={!canEdit}
              value={draft.lookupRegistryDefId === null ? '' : String(draft.lookupRegistryDefId)}
              error={
                canEdit && draft.lookupRegistryDefId === null
                  ? t('registries.fieldForm.errLookup')
                  : undefined
              }
              data={[{ value: '', label: '—' }, ...registryOptions]}
              onChange={(next) => {
                if (next === null) return;
                onChange({
                  ...draft,
                  lookupRegistryDefId: next === '' ? null : Number(next),
                });
              }}
            />
            <CompositionFieldOptions
              definition={definition}
              draft={draft}
              otherNew={otherNew}
              canEdit={canEdit}
              onChange={onChange}
            />
          </>
        )}

        {isNumeric && (
          <Select
            allowDeselect={false}
            label={t('registries.unit')}
            description={t('registries.fieldForm.unitHint')}
            disabled={!canEdit}
            value={draft.unitId === null ? '' : String(draft.unitId)}
            data={[{ value: '', label: '—' }, ...unitOptions]}
            onChange={(next) => {
              if (next === null) return;
              onChange({
                ...draft,
                unitId: next === '' ? null : Number(next),
              });
            }}
          />
        )}

        {levelOptions.length > 0 && (
          <Select
            allowDeselect={false}
            label={t('registries.fieldForm.level')}
            description={t('registries.fieldForm.levelHint')}
            disabled={!canEdit}
            value={draft.levelCode}
            data={[{ value: '', label: t('registries.fieldForm.levelAll') }, ...levelOptions]}
            onChange={(next) => { if (next !== null) onChange({ ...draft, levelCode: next }); }}
          />
        )}

        {!linkOnly && registryRoleOptions(draft.dataType, draft.systemRole).length > 1 && (
          <Select
            allowDeselect={false}
            label={t('fieldRoles.label')}
            description={t('fieldRoles.hint')}
            disabled={!canEdit}
            value={draft.systemRole}
            data={registryRoleOptions(draft.dataType, draft.systemRole)}
            onChange={(next) => { if (next !== null) onChange({ ...draft, systemRole: next }); }}
          />
        )}

        <Checkbox
          label={t('registries.required')}
          description={
            requiredLocked && !draft.isRequired
              ? t('registries.fieldForm.requiredLocked')
              : t('registries.fieldForm.requiredHint')
          }
          error={requiredLocked && draft.isRequired ? t('registries.fieldForm.requiredLocked') : undefined}
          // ⚠ We do not disable an already checked flag: a state from a draft must be clearable.
          disabled={!canEdit || (requiredLocked && !draft.isRequired)}
          checked={draft.isRequired}
          onChange={(event) => onChange({ ...draft, isRequired: event.currentTarget.checked })}
        />

        <Checkbox
          label={t('registries.keyField')}
          description={t('registries.fieldForm.keyHint')}
          disabled={!canEdit}
          checked={draft.isKey}
          onChange={(event) => onChange({ ...draft, isKey: event.currentTarget.checked })}
        />
      </Stack>
    </Paper>
  );
}
