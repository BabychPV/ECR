import type { JSX } from 'react';
import { ActionIcon, Checkbox, Group, Select, TextInput } from '@mantine/core';
import { findUnit } from '@/features/units/unitChoice';
import { t } from '@/shared/i18n';
import './columnFields.css';
import type { UnitOption } from './names';
import { SimpleColumnKinds, isNumericKind, type DraftColumn } from './ops';

/**
 * Fields of one column: name, type, unit, «required», «key» (Permits, PM-08c).
 *
 * Shared by the «Add a column» dialog and the «Columns» step of the «Add a table» wizard: in the mockup it is one and the
 * same form. The component is controlled — the caller holds the state.
 *
 * ⚠ The `Lookup` type (list) is not created here: the column inspector configures it. But a column
 * copied from another table may have it, then the type is shown and locked.
 * ⚠ A unit is available only for numeric types (`Decimal`, `Int`); changing the type to a non-numeric one resets it.
 */
export interface ColumnFieldsProps {
  /** Field `id` prefix: the wizard step uses it to focus the invalid field. */
  readonly idPrefix: string;

  /** Name field label: «Name (English)» in the dialog, «Column 2» in the wizard. */
  readonly nameLabel: string;
  readonly value: DraftColumn;
  readonly units: readonly UnitOption[];

  /** Show «Key» (in the single-column dialog the key does not change). */
  readonly showKey: boolean;
  readonly nameError?: string | undefined;

  /** The name field is the initial focus of the dialog (Mantine `data-autofocus`). */
  readonly autoFocusName?: boolean | undefined;
  readonly onChange: (patch: Partial<DraftColumn>) => void;

  /** Only in the wizard: remove the column. */
  readonly onRemove?: (() => void) | undefined;
  readonly removeDisabled?: boolean | undefined;
}

/**
 * Column type label.
 *
 * ⛔ Each key — as a literal: the `EndpointCoverageTests` guard does not let through a key composed in a template
 * string. An unknown type (the server added a new one) is shown by its code, not `⟦…⟧`.
 */
function typeLabel(dataType: string): string {
  switch (dataType) {
    case 'String':
      return t('permits.editor.dialogs.type.String');
    case 'Decimal':
      return t('permits.editor.dialogs.type.Decimal');
    case 'Int':
      return t('permits.editor.dialogs.type.Int');
    case 'Date':
      return t('permits.editor.dialogs.type.Date');
    case 'Bool':
      return t('permits.editor.dialogs.type.Bool');
    case 'Lookup':
      return t('permits.editor.dialogs.type.Lookup');
    default:
      return dataType;
  }
}

export function ColumnFields({
  idPrefix,
  nameLabel,
  value,
  units,
  showKey,
  nameError,
  autoFocusName,
  onChange,
  onRemove,
  removeDisabled,
}: ColumnFieldsProps): JSX.Element {
  const typeData: { value: string; label: string }[] = SimpleColumnKinds.map((kind) => ({
    value: kind,
    label: typeLabel(kind),
  }));
  if (!SimpleColumnKinds.some((kind) => kind === value.dataType)) {
    typeData.push({ value: value.dataType, label: typeLabel(value.dataType) });
  }

  const numeric = isNumericKind(value.dataType);

  return (
    <div className="pm-col-fields">
      <div className="pm-col-fields__name">
        <TextInput
          id={`${idPrefix}-name`}
          label={nameLabel}
          value={value.name}
          error={nameError}
          {...(autoFocusName === true ? { 'data-autofocus': true } : {})}
          onChange={(event) => {
            onChange({ name: event.currentTarget.value });
          }}
        />
      </div>

      <div className="pm-col-fields__type">
        <Select
          id={`${idPrefix}-type`}
          label={t('permits.editor.dialogs.col.type')}
          data={typeData}
          value={value.dataType}
          allowDeselect={false}
          disabled={value.dataType === 'Lookup'}
          onChange={(next) => {
            if (next === null) return;
            onChange(isNumericKind(next) ? { dataType: next } : { dataType: next, unitId: null });
          }}
        />
      </div>

      <div className="pm-col-fields__unit">
        <Select
          id={`${idPrefix}-unit`}
          label={t('permits.editor.dialogs.col.unit')}
          data={units.map((unit) => ({ value: String(unit.id), code: unit.code, label: unit.label }))}
          filter={findUnit}
          value={value.unitId === null ? null : String(value.unitId)}
          placeholder={t('permits.editor.dialogs.col.noUnit')}
          searchable
          clearable
          disabled={!numeric}
          onChange={(next) => {
            onChange({ unitId: next === null ? null : Number(next) });
          }}
        />
      </div>

      <div className="pm-col-fields__full">
        <Group gap="md" wrap="wrap">
          <Checkbox
            id={`${idPrefix}-required`}
            label={t('permits.editor.dialogs.col.required')}
            checked={value.required || value.key}
            disabled={value.key}
            onChange={(event) => {
              onChange({ required: event.currentTarget.checked });
            }}
          />

          {showKey ? (
            <Checkbox
              id={`${idPrefix}-key`}
              label={t('permits.editor.dialogs.col.key')}
              checked={value.key}
              onChange={(event) => {
                onChange({ key: event.currentTarget.checked });
              }}
            />
          ) : null}

          {onRemove === undefined ? null : (
            <ActionIcon
              variant="subtle"
              color="statusError"
              aria-label={t('permits.editor.dialogs.col.remove')}
              disabled={removeDisabled === true}
              onClick={onRemove}
            >
              ×
            </ActionIcon>
          )}
        </Group>
      </div>
    </div>
  );
}
