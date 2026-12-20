import type { ValidationResultResponse } from '@/api/types';

/**
 * ✎ UAT 08.11 (d4, F13-p209): WHEN the validation was shown — for an empty Issues list.
 *
 * A fresh run in this tab — the moment from the server response (`validatedAt`), otherwise the moment the request completed.
 * A saved result — `validatedAt` from `GET …/validation` (the server used not to return it, and an empty list
 * said "nothing found" without saying when). `validated: false` — there was no validation, no moment.
 */
export function validationCheckedAt(
  fresh: { readonly result: ValidationResultResponse; readonly at: Date } | null,
  stored: ValidationResultResponse | undefined,
): Date | null {
  if (fresh !== null) return dateOf(fresh.result.validatedAt) ?? fresh.at;
  if (stored === undefined || !stored.validated) return null;

  return dateOf(stored.validatedAt);
}

function dateOf(value: string | null | undefined): Date | null {
  if (value === null || value === undefined || value === '') return null;
  const date = new Date(value);

  return Number.isNaN(date.getTime()) ? null : date;
}
