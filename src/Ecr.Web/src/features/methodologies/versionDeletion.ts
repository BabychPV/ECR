import type { MethodologyDraftVersionDto } from '@/api/types';

/**
 * The "delete a version draft" decisions (`BE-25`) that are not markup.
 *
 * ⚠ The prohibition is held by the server (`MethodologyVersion.EnsureDeletable`): the button here
 * only does not lead into a refusal that is visible in advance.
 *
 * ⚠ Parsing of the `409` refusal is gone from here: the reason (`versionNotDraft` /
 * `versionUsedInCalculations`) is returned by the server in `detail`, assembled from the catalog
 * by `messageKey`, and is shown by the standard `ErrorAlert`.
 */

/**
 * Whether to show the delete button in a version row.
 *
 * ⛔ Only `Draft`: a published and a retired one have already calculated numbers
 * submitted to the regulator. Whether a DRAFT was used in calculations (`UsedInCalculations`), the client
 * does not know - this is a server refusal, which we show as the reason.
 */
export function mayDeleteVersion(version: MethodologyDraftVersionDto, allowed: boolean): boolean {
  return allowed && version.status === 'Draft';
}
