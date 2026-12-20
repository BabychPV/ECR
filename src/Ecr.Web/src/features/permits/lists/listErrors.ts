import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { showApiError, showErrorText } from '@/shared/ui/notify';

/** Refusal of `PUT /permit-lists/{key}/items` "such a value already exists in the list" (`ChangePermitListItemsHandler.RequireUnique*`). */
const DuplicateValueKey = 'err.ECR-PRM-0422.choicesInvalid';

/**
 * AU-13 N3: a repeated list value — human text with the list name and the repeated value, not
 * "The values of column "shared:LAND_REGION"…" (the server returns the internal list key in `columnCode`).
 * Other refusals — as always, `showApiError`. One toast: the change itself is marked `meta.handled` (`useChangeListItems`).
 */
export function showListChangeError(error: unknown, list: string, value: string): void {
  if (
    error instanceof EcrApiError &&
    error.problem.errorCode === 'ECR-PRM-0422' &&
    error.problem.extensions2?.['messageKey'] === DuplicateValueKey &&
    value.trim() !== ''
  ) {
    showErrorText(t('permits.lists.duplicateValue', { list, value: value.trim() }));

    return;
  }
  showApiError(error);
}
