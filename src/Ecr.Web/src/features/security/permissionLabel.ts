import { hasText, t } from '@/shared/i18n';

/**
 * A human-readable permission name - and the code that stays on screen (`U-11`).
 *
 * ⛔ The `/admin/security` permission matrix labelled 41 columns with a raw code
 * (`Calculation.EditConstant`, `System.ManageLocalization`). This is the same class
 * of "server code as screen text" that was already removed from `TemplatesPage` (#437),
 * slice and report-version badges (#438), `ValidationPanel`/`ExpressionsPage`/
 * `PeriodsPage` (#440) and `MethodologyVersionsPage` (#441): a code is not interface
 * text, it is not translated, and the product holds three languages (`D-95`).
 * The method is the same as there - a catalog key, not a custom table in the component.
 *
 * ⚠ But there is a difference from those four, and it is deliberate: the code is **not hidden**.
 * The security administrator works precisely with codes - they stand in `09-seed.sql`, in the
 * `DangerousPermissionsGranted` log, in `ECR-AUTH-0403
 * (Requires permission {permission})` refusals and in composite role templates
 * (`Report.%`). Removing the code would force them to guess every time which
 * name corresponds to what is written in the log. Hence `TwoLine`
 * (`KIT.md` §1.7: "human labels instead of codes, the code muted as a second
 * line"), the same primitive already used on other lists.
 *
 * ⛔ The fallback is the CODE ITSELF, not `⟦permission.…⟧`. The permission catalog comes
 * from the server, and tomorrow there will be a 42nd permission; a key for it in `09-seed.sql`
 * will not exist yet. `t()` would draw an unintelligible marker in place of an intelligible code
 * - i.e. it would worsen the screen exactly at the moment something new
 * appears on it. Verified by a separate test (`permissionLabel.test.ts`).
 */

/** Catalog key for a permission name. The code is written as the server names it. */
export function permissionLabelKey(code: string): string {
  return `permission.${code}`;
}

/** Permission name in the interface language; no string in the catalog - the code itself. */
export function permissionLabel(code: string): string {
  const key = permissionLabelKey(code);

  return hasText(key) ? t(key) : code;
}
