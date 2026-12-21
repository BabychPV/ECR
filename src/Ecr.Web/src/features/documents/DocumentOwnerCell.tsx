import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * ✎ D-450 + the coordinator's live pass 08.11 (P3): the "Owner" column of the document list.
 *
 * ⛔ Root of "a service account has "—" in every row": this is the INTENTIONAL hiding R-7
 * (`DocumentSheetVisibility.For`): a reader who has at least one sheet closed in the document's project (a role with `scope` on a
 * sheet — service accounts have those) does not see "who and when edited" and the owner — otherwise this would reveal the
 * editor of the hidden sheet. The server then returns `ownerDisplayName = null` and `modifiedAt = null`; a document
 * ALWAYS has `modifiedAt` (`Document.ModifiedAt` is not nullable), so its absence is the sign of hiding.
 * Before, the cell showed a bare "—" with a hint only on hover ("Owner not shown") — without a reason.
 * Now the reason is visible from the keyboard too (`tabIndex` + `aria-label`, hint `title`): "hidden part of the document" or "the owner's
 * account does not exist".
 */
export function DocumentOwnerCell({
  ownerDisplayName,
  modifiedAt,
}: {
  readonly ownerDisplayName: string | null | undefined;
  readonly modifiedAt: string | null | undefined;
}): JSX.Element {
  if (typeof ownerDisplayName === 'string') {
    return (
      <Text size="sm" className="ecr-docs-owner" title={ownerDisplayName}>
        {ownerDisplayName}
      </Text>
    );
  }

  const hidden = modifiedAt === null || modifiedAt === undefined;
  const reason = hidden ? t('documents.ownerHidden') : t('documents.ownerUnknown');

  return (
    // ⚠ Not `Hint` (Popover): it added ~3 KB to the DocumentsPage route budget (D-132). The reason is a hint
    // (`title`) and for the screen reader (`aria-label`), in the tab order.
    <Text span c="dimmed" tabIndex={0} title={reason} aria-label={reason} data-owner={hidden ? 'hidden' : 'unknown'}>
      —
    </Text>
  );
}
