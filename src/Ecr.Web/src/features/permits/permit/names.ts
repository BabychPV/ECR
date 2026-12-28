import { DefaultLanguage, language } from '@/shared/i18n';

/*
 * Names in the user's language — separate from `model.ts` (D-132, route budget of `PermitPage`): the header and Overview take
 * only them, while `model.ts` drags in paste parsing (`pasteRows` → `rc812/rowModel`), needed only by the table tab.
 * The names of units are in `unitLabels.ts`: the crumbs of the shell take this file, so what is imported here loads with every page.
 * `model.ts` re-exports both — existing imports do not change.
 */

/**
 * U-1 (audit 2026-11): server limits (`PermitInput.MaxNumber` / `MaxLocation`, `src/Ecr.Application/Permits/PermitInput.cs`)
 * — in the field, not a 422 toast after "Save". Here, not in `model.ts`: the header and the wizard are not burdened by paste parsing (D-132).
 */
export const PermitNumberMax = 200;
export const PermitLocationMax = 500;

/** Name in the user's language: their language → English → the first available. */
export function localName(names: Readonly<Record<string, string>>): string {
  const exact = names[language()];
  if (exact !== undefined && exact !== '') return exact;
  const fallback = names[DefaultLanguage];
  if (fallback !== undefined && fallback !== '') return fallback;
  return Object.values(names).find((value) => value !== '') ?? '';
}
