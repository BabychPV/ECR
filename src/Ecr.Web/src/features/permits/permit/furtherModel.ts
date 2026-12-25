import { expandExponentInput } from '@/shared/format/number';
import { normalizeUserDecimal } from '@/shared/format/userDecimal';
import { t } from '@/shared/i18n';
import type { Permit } from '../api/types';

/*
 * Header fields without a role: the application knows only what the permit type says about them (name, data type, required).
 * Pure rules, shared by the permit form, the renewal dialog and the "New permit" wizard.
 */

export type FurtherField = Permit['fields'][number];

/** Text of each field by its code; empty - no value. */
export type FurtherValues = Readonly<Record<string, string>>;

/** Longest text the server stores. */
export const FurtherTextMax = 1000;

/** More fields than this: the empty optional ones are folded. */
export const FoldFrom = 8;

export function valuesOf(fields: readonly FurtherField[]): FurtherValues {
  return Object.fromEntries(fields.map((field) => [field.code, field.value ?? '']));
}

/** A flag has no "not filled in" on the screen: a required one that nobody touched is "No". */
function isMissing(field: FurtherField, value: string): boolean {
  return field.required && field.dataType !== 'Bool' && value.trim() === '';
}

/** The number as the server reads it, or `null`. Digits are never rounded: the text stays a text. */
function wireNumber(text: string): string | null {
  const parsed = normalizeUserDecimal(text);

  return parsed.kind === 'number' ? expandExponentInput(parsed.text) : null;
}

/** Digits a number may have: before the point, after it and in all (`RegistryValue` on the server). More is refused, never rounded. */
const NumberDigits = { before: 18, after: 16, total: 28 } as const;

function isTooLong(number: string): boolean {
  const [whole = '', fraction = ''] = number.replace(/^[+-]/, '').split('.');
  const before = whole.replace(/^0+/, '').length;
  const after = fraction.replace(/0+$/, '').length;

  return before > NumberDigits.before || after > NumberDigits.after || before + after > NumberDigits.total;
}

/** Text of the error under each wrong field, by code: a mirror of the server checks. */
export function furtherErrors(fields: readonly FurtherField[], values: FurtherValues): Readonly<Record<string, string>> {
  const errors: Record<string, string> = {};
  for (const field of fields) {
    if (field.isRetired === true) continue;
    const value = (values[field.code] ?? '').trim();
    if (isMissing(field, value)) errors[field.code] = t('permits.further.required');
    else if (value !== '' && (field.dataType === 'Decimal' || field.dataType === 'Int')) {
      const number = wireNumber(value);
      if (number === null) errors[field.code] = t('permits.further.number');
      else if (field.dataType === 'Int' && !/^-?\d+$/.test(number)) errors[field.code] = t('permits.further.integer');
      else if (isTooLong(number)) errors[field.code] = t('permits.further.numberTooLong', NumberDigits);
    }
  }

  return errors;
}

/** Values for the request; an empty text clears the field. Call only without errors. */
export function furtherBody(fields: readonly FurtherField[], values: FurtherValues): Record<string, string> {
  // A retired field is read only: it is not sent, so a new permit does not get it and an old one keeps what it has.
  return Object.fromEntries(
    fields.filter((field) => field.isRetired !== true).map((field) => {
      const value = (values[field.code] ?? '').trim();
      if (field.dataType === 'Bool') return [field.code, value === '' && field.required ? 'false' : value];
      if (field.dataType === 'Decimal' || field.dataType === 'Int') return [field.code, value === '' ? '' : (wireNumber(value) ?? value)];

      return [field.code, value];
    }),
  );
}

/** Required fields without a value, flags too: the server refuses a renewal while one of them has none. */
export function missingFields(fields: readonly FurtherField[]): FurtherField[] {
  return fields.filter((field) => field.isRetired !== true && field.required && (field.value ?? '') === '');
}

/** Fields to fold: in a long list the optional ones that are empty in the saved permit. */
export function foldedFields(fields: readonly FurtherField[]): FurtherField[] {
  return fields.length <= FoldFrom ? [] : fields.filter((field) => !field.required && (field.value ?? '') === '');
}
