import type { JSX } from 'react';
import { Button, Select, Switch, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DecimalInput } from '@/shared/ui/DecimalInput';
import { scopeOf, type PickerScope } from '../lib/pickerScope';
import { DateField } from './DateField';
import { isLookup, pickerOptions, type FormValues, type PermitField, type PickerData } from './model';
import './permit.css';

export interface RowFieldsProps {
  readonly fields: readonly PermitField[];
  readonly form: FormValues;
  /** Field errors by column code (the text is already ready). */
  readonly errors: Readonly<Record<string, string>>;
  readonly onChange: (code: string, value: string) => void;
  readonly readOnly: boolean;
  readonly picker: PickerData;
  /** Picker values are still being read. */
  readonly pickerPending: boolean;
  /**
   * «Not in the list? Add a value…»: for a field — an action that opens the add dialog, or `null`/`undefined` if there is nothing
   * to add (no right, the list is a permit table, an expired permit).
   */
  readonly addValue?: (field: PermitField) => (() => void) | null;
}

function scopeHint(field: PermitField, scope: PickerScope): string {
  const source = field.source;
  switch (scope) {
    case 'shared':
      return t('permits.page.row.hintShared', { name: source.listRegistryCode ?? '' });
    case 'type':
      return t('permits.page.row.hintType');
    case 'permit':
      return t('permits.page.row.hintPermit', { name: source.siblingTableCode ?? '' });
  }
}

function Field(props: RowFieldsProps & { field: PermitField }): JSX.Element {
  const { field, form, errors, onChange, picker, pickerPending, addValue } = props;
  const retired = field.source.isRetired === true;
  const column = retired ? { ...field.column, label: `${field.column.label} (${t('registries.field.retired')})` } : field.column;
  const readOnly = props.readOnly || retired;
  const value = form[column.code] ?? '';
  const error = errors[column.code];
  const required = column.required === true;

  if (column.type === 'bool') {
    return (
      <div className="pp-switch">
        {/* Empty label row: the switch stands on the control line of the neighbouring fields. The screen reader does not see it. */}
        <span className="pp-label-spacer" aria-hidden="true" />
        <Switch
          label={column.label}
          checked={value === 'true'}
          disabled={readOnly}
          onChange={(event) => onChange(column.code, event.currentTarget.checked ? 'true' : 'false')}
        />
      </div>
    );
  }

  if (isLookup(column)) {
    const options = pickerOptions(field, picker);
    const add = readOnly ? null : (addValue?.(field) ?? null);
    const select = (
      <Select
        label={column.label}
        required={required}
        data={options}
        value={value === '' ? null : value}
        onChange={(next) => onChange(column.code, next ?? '')}
        disabled={readOnly}
        searchable
        clearable={!required}
        error={error}
        description={scopeHint(field, scopeOf(column))}
        // Hint BELOW the field, the standard way (Mantine computes the spacing itself): CSS `order` only reordered visually, while the «hint
        // above the field» spacing remained - NAE stood 2 px lower than neighbours (e2e naeUx, 05.11).
        inputWrapperOrder={['label', 'input', 'description', 'error']}
        placeholder={pickerPending ? t('common.loading') : undefined}
        nothingFoundMessage={t('permits.page.row.noValues')}
      />
    );
    if (add === null) return select;

    return (
      <div className="pp-with-add" data-add-value-field={column.code}>
        {select}
        <Button variant="subtle" size="xs" onClick={add} data-add-value="">
          {t('permits.page.row.addValue')}
        </Button>
      </div>
    );
  }

  if (column.type === 'date') {
    return (
      <DateField
        label={column.label}
        required={required}
        value={value}
        error={error}
        disabled={readOnly}
        onChange={(next) => onChange(column.code, next)}
      />
    );
  }

  const unit =
    column.unit === undefined
      ? {}
      : {
          rightSection: (
            <Text size="xs" c="dimmed">
              {column.unit}
            </Text>
          ),
          rightSectionWidth: 56,
        };

  // Number: without focus — a readable representation with the exact one in the hint, on focus — the stored string in full (human 25.11).
  if (column.type === 'number') {
    return (
      <DecimalInput
        label={column.label}
        required={required}
        value={value}
        readOnly={readOnly}
        error={error}
        onValueChange={(next) => onChange(column.code, next)}
        {...unit}
      />
    );
  }

  return (
    <TextInput
      label={column.label}
      required={required}
      value={value}
      readOnly={readOnly}
      error={error}
      onChange={(event) => onChange(column.code, event.currentTarget.value)}
      {...unit}
    />
  );
}

/**
 * Row form fields by column types (mockup `field(c)`): text, number with unit, date, Yes/No, lists from three
 * scopes. Column groups are expandable blocks; the first group is open, the rest — only when it has a required field
 * of the new row or an error.
 *
 * «Not in the list? Add a value…» (PM-08e): under a shared list or a this-type-only list field, if `addValue`
 * gives an action (there is a right on the list); the dialog writes the value into the list itself, not into the permit.
 */
export function RowFields(props: RowFieldsProps & { readonly isNew: boolean }): JSX.Element {
  const groups = new Map<string, PermitField[]>();
  for (const field of props.fields) {
    const name = field.column.group ?? t('permits.page.row.groupMain');
    groups.set(name, [...(groups.get(name) ?? []), field]);
  }

  return (
    <div className="pp-stack">
      {[...groups.entries()].map(([name, members], index) => {
        const open =
          index === 0 ||
          members.some((member) => props.errors[member.column.code] !== undefined) ||
          (props.isNew && members.some((member) => member.column.required === true));
        const content = (
          <div className="pp-form-grid">
            {members.map((field) => (
              // `.pp-field` — a grid cell: the label, control, hint and error of each field stand under
              // one rule (permit.css), so the tops of controls match in a grid row no matter which field has a hint.
              <div key={field.column.code} className="pp-field" data-pp-field={field.column.code}>
                <Field {...props} field={field} />
              </div>
            ))}
          </div>
        );

        return index === 0 && groups.size === 1 ? (
          <div key={name}>{content}</div>
        ) : (
          <details key={name} open={open} className="pp-group">
            <summary>{`${name} (${t('permits.page.row.fieldCount', { count: members.length })})`}</summary>
            {content}
          </details>
        );
      })}
    </div>
  );
}
