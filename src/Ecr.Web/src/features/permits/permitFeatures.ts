/**
 * Permits section flags.
 *
 * `permitSheetBindings` — bindings of sheet tables to a permit (PM-09/PM-11: the "Permit binding" tab of the template
 * table settings, the "Sheet bindings" section, "Read by" of the card and the list). Human 30.10 (plan PERMIT-USAGE, item 1):
 * a permit is linked to data ONLY by value (a header field or a Lookup column to the permit list), bindings are not
 * needed. Therefore the flag is OFF: UI entry points are hidden, the code, model and migrations remain.
 *
 * Enable in one browser (checking the old path, e2e `permitBindings.spec.ts`):
 * `localStorage.setItem('ecr.feature.permitSheetBindings', 'on')`.
 */
export const PermitSheetBindingsFlag = 'ecr.feature.permitSheetBindings';

/** /** Whether to show the sheet-binding entry points. By default — no; storage unavailable — also no. */
export function permitSheetBindingsEnabled(): boolean {
  try {
    return globalThis.localStorage?.getItem(PermitSheetBindingsFlag) === 'on';
  } catch {
    return false;
  }
}
