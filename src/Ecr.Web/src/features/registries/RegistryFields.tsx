import { useState, type JSX } from 'react';
import { Anchor, Badge, Button, Checkbox, Group, Select, Stack, Table, Text, Title } from '@mantine/core';
import type { RegistryDefinitionDto } from '@/api/types';
import { isFieldComplete, type LevelEdits, type RoleEdits, type FieldDraft } from './definition';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { useListFocus } from '@/shared/a11y/focusHooks';
import { FieldRoleCell } from './FieldRoleCell';
import { RegistryFieldForm } from './RegistryFieldForm';
import './registryConstructor.css';

/**
 * Registry fields (`FR-8.3`, `FR-8.12`).
 *
 * ⛔ EXISTING fields are shown, not edited, and that is a decision (`D2-202`). The code,
 * type and key-ness of an existing field reinterpret already stored values: the code is
 * what expressions and mapping refer to the field by; the type is how the column
 * `dic.RegistryValue` is read; key-ness enters the record's business key. A form that
 * lets them be changed promises what the server does not do (`SaveRegistryDefinitionHandler.ApplyFields`
 * rejects a code/type mismatch for an existing `id` with a separate message).
 *
 * ⚠ ADDING a new field is a different action, and D2-202 does not forbid it: the server already
 * tells "new" from "edit of an existing" by `id === null`
 * (`RegistryFieldSaveDto`), exactly as for the rules below. Before this fix the
 * UI simply had no button that would use it — a registry created
 * through `/admin/registries` could not get a single field, and without a key
 * field the server refuses to save any change of the description at all
 * (`ECR-REG-0422`, "would be left without any key field").
 *
 * ⚠ The "key" flag is shown explicitly: it is the key fields that narrow
 * access (`RoleAssignment.ScopeJson`), and an administrator who cannot see which
 * fields are key cannot explain why the rights scope looks the way it does.
 */
export function RegistryFields({
  definition,
  canEdit,
  newFields,
  registryOptions,
  unitOptions = [],
  entryCount = null,
  levelOptions = [],
  levelEdits = {},
  onChangeLevel,
  roleEdits = {},
  onChangeRole,
  onAddField,
  onChangeField,
  onRemoveField,
  onOpenField,
}: {
  readonly definition: RegistryDefinitionDto;
  readonly canEdit: boolean;

  /** Opens the panel of a published field (who uses it, retire, bring back); without it the code is plain text. */
  readonly onOpenField?: (fieldCode: string) => void;

  /** New fields added in this session — not saved yet (`FieldDraft`). */
  readonly newFields: readonly FieldDraft[];

  /** Registries to choose the target of a `Lookup` field from — code and name. */
  readonly registryOptions: readonly { value: string; label: string }[];

  /** Units of measure (`GET /api/v1/units`) for an `Int`/`Decimal` field and for the labels of existing fields. */
  readonly unitOptions?: readonly { value: string; label: string }[];

  /**
   * How many entries are in the registry (`RegistryDefDto.entryCount`); `0` — a new field may be required,
   * `null`/unknown — no (the server rejects a required new field when entries exist).
   */
  readonly entryCount?: number | null;
  /** Levels of a hierarchical registry (code and name); empty - the registry is flat: no column and no level choice. */
  readonly levelOptions?: readonly { value: string; label: string }[];
  /** Level edits of existing fields, not saved yet. */
  readonly levelEdits?: LevelEdits;
  readonly onChangeLevel?: (fieldId: number, levelCode: string) => void;
  /** Role edits of existing fields, not saved yet. */
  readonly roleEdits?: RoleEdits;
  readonly onChangeRole?: (fieldId: number, role: string) => void;
  readonly onAddField: () => void;
  readonly onChangeField: (index: number, field: FieldDraft) => void;
  readonly onRemoveField: (index: number) => void;
}): JSX.Element {
  const focus = useListFocus(newFields.length);
  const mayBeRequired = entryCount === 0;
  const hasLevels = levelOptions.length > 0;
  const [showRetired, setShowRetired] = useState(false);
  const retiredCount = definition.fields.filter((field) => field.isRetired === true).length;
  const shown = definition.fields.filter((field) => showRetired || field.isRetired !== true);

  // ⚠ The link target and the unit are shown by name, not by a numeric id: a number says nothing
  // to someone who does not keep the registry table in their head. The list is still loading — the number stays.
  const nameOf = (options: readonly { value: string; label: string }[], id: number | null): string =>
    id === null ? '—' : (options.find((option) => option.value === String(id))?.label ?? String(id));

  return (
    <Stack gap="xs" ref={focus.container}>
      <Group justify="space-between" align="center">
        <Title order={2} size="h5">
          {t('registries.tabFields')}
        </Title>

        {/* ⛔ This is the fix: before it, on the whole constructor page there was not
            a single control that added a field — unlike the neighbouring
            `RegistryRules` tab, where "Add rule" works even
            with zero rules. */}
        <Group gap="sm">
          {retiredCount > 0 && (
            <Checkbox
              label={t('registries.field.showRetired', { count: retiredCount })}
              checked={showRetired}
              onChange={(event) => setShowRetired(event.currentTarget.checked)}
            />
          )}
          {canEdit && (
            <Button
              ref={focus.addButton}
              variant="default"
              onClick={() => {
                focus.added();
                onAddField();
              }}
            >
              {t('registries.addField')}
            </Button>
          )}
        </Group>
      </Group>

      {/* The "what is a field" intro is needed only by an empty registry; later it only takes space. */}
      {definition.fields.length === 0 && (
        <Text size="xs" c="dimmed">
          {t('registries.fieldForm.intro')}
        </Text>
      )}

      <Table striped highlightOnHover className="ecr-registry-table">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('registries.code')}</Table.Th>
            <Table.Th>{t('registries.name')}</Table.Th>
            <Table.Th>{t('registries.dataType')}</Table.Th>
            <Table.Th>{t('registries.required')}</Table.Th>
            <Table.Th>{t('registries.keyField')}</Table.Th>
            <Table.Th>{t('registries.lookup')}</Table.Th>
            <Table.Th>{t('registries.unit')}</Table.Th>
            <Table.Th>{t('fieldRoles.label')}</Table.Th>
            {hasLevels && <Table.Th>{t('registries.fieldForm.level')}</Table.Th>}
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {/* ⚠ Without this row a registry without fields is bare table headings
              that read as "still loading". */}
          {definition.fields.length === 0 && newFields.length === 0 && (
            <Table.Tr data-registry-fields-empty="">
              <Table.Td colSpan={hasLevels ? 9 : 8}>
                <Text size="sm" c="dimmed">
                  {t('registries.noFields')}
                </Text>
              </Table.Td>
            </Table.Tr>
          )}
          {shown.map((field) => (
            <Table.Tr key={field.id}>
              <Table.Td>
                <Group gap="xs" wrap="nowrap">
                  {onOpenField === undefined ? (
                    field.code
                  ) : (
                    <Anchor component="button" type="button" size="sm" onClick={() => onOpenField(field.code)}>
                      {field.code}
                    </Anchor>
                  )}
                  {field.isRetired === true && (
                    <Badge size="xs" variant="light" color="gray">
                      {t('registries.field.retired')}
                    </Badge>
                  )}
                </Group>
              </Table.Td>
              <Table.Td>{localized(field.nameL10n)}</Table.Td>
              <Table.Td>{field.dataType}</Table.Td>
              <Table.Td>{field.isRequired ? t('registries.yes') : '—'}</Table.Td>
              <Table.Td>{field.isScopeField ? t('registries.yes') : '—'}</Table.Td>
              <Table.Td>{nameOf(registryOptions, field.lookupRegistryDefId)}</Table.Td>
              <Table.Td>{nameOf(unitOptions, field.unitId)}</Table.Td>
              <Table.Td>
                <FieldRoleCell
                  field={field}
                  edited={roleEdits[field.id]}
                  onChange={canEdit && field.isRetired !== true ? onChangeRole : undefined}
                />
              </Table.Td>
              {hasLevels && (
                <Table.Td>
                  {canEdit && onChangeLevel !== undefined && field.isRetired !== true ? (
                    <Select
                      allowDeselect={false}
                      size="xs"
                      aria-label={t('registries.fieldLevelFor', { field: field.code })}
                      value={field.id in levelEdits ? (levelEdits[field.id] ?? '') : (field.levelCode ?? '')}
                      data={[{ value: '', label: t('registries.fieldForm.levelAll') }, ...levelOptions]}
                      onChange={(next) => { if (next !== null) onChangeLevel(field.id, next); }}
                    />
                  ) : (
                    (levelOptions.find((option) => option.value === field.levelCode)?.label ?? t('registries.fieldForm.levelAll'))
                  )}
                </Table.Td>
              )}
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>

      {/* ⚠ Only NEW fields — the form is editable. An existing field in the table above stays text, not
          an input: D2-202 concerns exactly them. */}
      {newFields.map((draft, index) => (
        <RegistryFieldForm
          key={`new-${index}`}
          definition={definition}
          draft={draft}
          index={index}
          otherNew={newFields}
          canEdit={canEdit}
          mayBeRequired={mayBeRequired}
          registryOptions={registryOptions}
          unitOptions={unitOptions}
          levelOptions={levelOptions}
          onChange={(field) => onChangeField(index, field)}
          onRemove={() => {
            focus.removed();
            onRemoveField(index);
          }}
        />
      ))}

      {newFields.some((draft) => !isFieldComplete(draft, mayBeRequired)) && (
        <Text size="xs" c="dimmed">
          {t('registries.fieldIncomplete')}
        </Text>
      )}
    </Stack>
  );
}
