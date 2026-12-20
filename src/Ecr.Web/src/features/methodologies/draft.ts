import type { MethodologyDraftVersionDto } from '@/api/types';

/**
 * Methodology configurator decisions that are **not markup** (`ФВ-9.15`).
 *
 * ✎ 24.11 (human decision "there must be only our new editor"): the formula editor was removed from the interface -
 * the formula draft (`FormulaDraft`, `formulaBody`) and the choice of the "default version" among formula versions
 * went with it; the current script version is chosen by `currentScriptVersion` (`newVersionEngine.ts`).
 */

/**
 * Whether the version content can be edited from the screen.
 *
 * ⛔ Two conditions, and neither replaces the other. `isEditable` is stated by the SERVER - it is the state
 * of the version (`ФВ-13.2`: a published one is immutable); the permission is stated by the profile
 * (`Calculation.EditFormula`). Showing edit actions without the first condition means
 * leading the user into an `ECR-CALC-0409` refusal; without the second - into `403`.
 *
 * ⚠ The prohibition is held not by this function but by the domain on the server. Here is only the absence
 * of buttons that would not work.
 */
export function mayEditContent(
  version: MethodologyDraftVersionDto | undefined,
  hasPermission: boolean,
): boolean {
  return version !== undefined && version.isEditable && hasPermission;
}