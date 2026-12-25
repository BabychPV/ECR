import { useState, type JSX } from 'react';
import { Button, Checkbox, Group, Stack, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DecimalInput } from '@/shared/ui/DecimalInput';
import { DateField } from './DateField';
import { foldedFields, FurtherTextMax, type FurtherField, type FurtherValues } from './furtherModel';
import { furtherText } from './furtherText';
import { localName } from './names';
import './permit.css';

export interface FurtherFieldsProps {
  readonly fields: readonly FurtherField[];
  readonly values: FurtherValues;
  /** Error texts by code. */
  readonly errors: Readonly<Record<string, string>>;
  readonly onChange: (code: string, value: string) => void;
}

function Field({ field, value, error, onChange }: {
  readonly field: FurtherField;
  readonly value: string;
  readonly error: string | undefined;
  readonly onChange: (value: string) => void;
}): JSX.Element {
  const label = localName(field.nameL10n) || field.code;
  if (field.dataType === 'Date') {
    return <DateField label={label} required={field.required} value={value} error={error} onChange={onChange} />;
  }
  if (field.dataType === 'Decimal' || field.dataType === 'Int') {
    return <DecimalInput label={label} required={field.required} value={value} error={error} onValueChange={onChange} />;
  }

  return (
    <TextInput
      label={label}
      required={field.required}
      maxLength={FurtherTextMax}
      value={value}
      error={error}
      onChange={(event) => onChange(event.currentTarget.value)}
    />
  );
}

/**
 * Inputs of the header fields without a role, in the order of the type; flags stand together at the end. In a long list the empty
 * optional fields are folded under a button - never a filled or a required one.
 */
export function FurtherFields({ fields, values, errors, onChange }: FurtherFieldsProps): JSX.Element {
  const [open, setOpen] = useState(false);
  const live = fields.filter((field) => field.isRetired !== true);
  // A retired field is shown only where the permit has a value of it, and never as an input of a new one.
  const retired = fields.filter((field) => field.isRetired === true && (field.value ?? '') !== '');
  const folded = open ? [] : foldedFields(live);
  const shown = live.filter((field) => !folded.includes(field));
  const flags = shown.filter((field) => field.dataType === 'Bool');

  return (
    <Stack gap="sm">
      <div className="pp-fields">
        {shown
          .filter((field) => field.dataType !== 'Bool')
          .map((field) => (
            <Field
              key={field.code}
              field={field}
              value={values[field.code] ?? ''}
              error={errors[field.code]}
              onChange={(value) => onChange(field.code, value)}
            />
          ))}
      </div>
      {flags.length > 0 && (
        <Group gap="lg">
          {flags.map((field) => (
            <Checkbox
              key={field.code}
              label={localName(field.nameL10n) || field.code}
              checked={values[field.code] === 'true'}
              onChange={(event) => onChange(field.code, event.currentTarget.checked ? 'true' : 'false')}
            />
          ))}
        </Group>
      )}
      {retired.length > 0 && (
        <div className="pp-fields">
          {retired.map((field) => (
            <TextInput
              key={field.code}
              label={`${localName(field.nameL10n) || field.code} (${t('registries.field.retired')})`}
              value={furtherText(field)}
              readOnly
            />
          ))}
        </div>
      )}
      {folded.length > 0 && (
        <Group>
          <Button variant="subtle" size="xs" onClick={() => setOpen(true)}>
            {t('permits.further.showEmpty', { count: folded.length })}
          </Button>
        </Group>
      )}
    </Stack>
  );
}
