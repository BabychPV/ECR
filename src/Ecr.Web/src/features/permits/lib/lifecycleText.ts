import { EcrApiError } from '@/api/client';
import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';

/**
 * PUI-10: a date at the end of a sentence. The Russian `formatDate` returns "10 янв. 2027 г." - the abbreviation dot of "г." itself
 * ends the sentence, while the template's dot after `{to}` produced "г..". Here ONE trailing dot is removed; for en/kz
 * (no dot at the end of a date) the string is unchanged.
 */
export function sentenceDate(text: string): string {
  return text.endsWith('.') ? text.slice(0, -1) : text;
}

/** /** Refusal key `422 ECR-PRM-0422`: the end date is outside the permit window (`PermitErrors.EndDateOutOfRange`). */
export const EndDateOutOfRangeKey = 'err.ECR-PRM-0422.endDateOutOfRange';

/** Refusal key `422 ECR-PRM-0422`: the permit type requires fields that would stay empty (`PermitErrors.FieldsRequired`). */
export function isFieldsRequired(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === 'err.ECR-PRM-0422.fieldsRequired';
}

/** The permit type changed since the screen read it: it requires another field now, or a field is gone. The screen reads the fields again. */
export function isFieldSetChanged(error: unknown): boolean {
  return (
    isFieldsRequired(error) ||
    (error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === 'err.ECR-PRM-0422.fieldUnknown')
  );
}

const IsoDate = /^\d{4}-\d{2}-\d{2}$/;

function humanDate(value: unknown): string {
  return typeof value === 'string' && IsoDate.test(value) ? formatDate(value) : '-';
}

/**
 * PUI-5: the refusal text "end date outside the window" with dates by the interface locale. The server puts raw
 * ISO dates (`2026-10-20`) into substitutions, and `showApiError` would substitute them as is. For other refusals - `null`: they are shown by `showApiError`.
 */
export function endDateOutOfRangeText(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] !== EndDateOutOfRangeKey) return null;

  return t('err.ECR-PRM-0422.endDateOutOfRange', {
    endDate: humanDate(extensions['endDate']),
    from: humanDate(extensions['from']),
    to: sentenceDate(humanDate(extensions['to'])),
  });
}
