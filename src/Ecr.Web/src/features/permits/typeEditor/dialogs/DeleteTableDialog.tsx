import type { JSX } from 'react';
import { useQuery } from '@tanstack/react-query';
import { getPermitTypeUsage } from '@/features/permits/api/typesApi';
import type { PermitType } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { hasPublishedVersion } from '../../lib/typeStatus';
import { findTable, referencesTo, type TypeDraft } from '../draftModel';
import { typeEditorKeys } from '../typeEditorKeys';
import { pickName } from './names';

/**
 * Confirmation of "Remove table" (Permits, consolidation PM-08b + PM-08c, counts — PM-03b2). Deleting a table is
 * an edit of the working copy (`removeTable`). What is in the dialog depends on the state:
 *
 * 1. another table's list references the table — not allowed, the dialog names the columns (we do not ask for counts);
 * 2. the type was never published or the table was added in this draft and is not saved — there cannot be data in it:
 *    a plain confirmation, no request;
 * 3. the type has a published version and the table is already saved — the client asks `GET …/usage` (counts of PUBLISHED
 *    tables) and, until there is a response, the button is disabled ("Checking…"):
 *    a. the table is published — not allowed: the server would reject the save with `422 ECR-PRM-0422 tableRemoved`, so
 *       we show the SAME catalog text + how many permits and rows remain untouched;
 *    b. the table is not among the published ones (it was added in the draft of a new version) — allowed: a plain confirmation
 *       and a note that no permit holds rows in it;
 *    c. the request failed — the dialog behaves as before PM-03b2 (a saved table of a published type cannot be deleted):
 *       without counts, but also without an extra promise.
 *
 * ⚠ The "allowed/not allowed" decision in 3a/3b is taken from what the server knows (the composition of the published version), not from
 * a client assumption; the server rule (`ValidateAgainstPublished`) did not change.
 */
export interface DeleteTableDialogProps {
  /** What the server knows: `version` and the saved composition. */
  readonly type: PermitType;
  /** Working copy (with edits the server has not seen yet). */
  readonly draft: TypeDraft;
  readonly tableCode: string;
  readonly onRemove: (tableCode: string) => void;
  readonly onClose: () => void;
}

export function DeleteTableDialog({ type, draft, tableCode, onRemove, onClose }: DeleteTableDialogProps): JSX.Element | null {
  const table = findTable(draft, tableCode);
  const columns = table === undefined ? [] : referencesTo(draft, table.code).map((ref) => `${ref.tableCode}.${ref.columnCode}`);
  const saved = table !== undefined && type.tables.some((entry) => entry.code.toLowerCase() === table.code.toLowerCase());
  const asksUsage = table !== undefined && columns.length === 0 && saved && hasPublishedVersion(type);

  // A fresh request on every open: a number from the previous dialog's cache could have gone stale.
  const usage = useQuery({
    queryKey: typeEditorKeys.usage(type.code),
    queryFn: () => getPermitTypeUsage(type.code),
    enabled: asksUsage,
    staleTime: 0,
    gcTime: 0,
    refetchOnWindowFocus: false,
    retry: false,
  });

  if (table === undefined) return null;

  const name = pickName(table.nameL10n) || table.code;
  const blockedText = `${t('err.ECR-PRM-0422.tableRemoved', { tableCode: table.code })} ${t('permits.editor.deleteTable.published')}`;
  const confirmText = t('permits.editor.deleteTable.confirm', { name });

  let text: JSX.Element | string = confirmText;
  let blocked = false;
  let note: string | undefined;
  // Counts of the published table are the essence of the refusal (a plain line); "nothing is lost" is only a clarification.
  let dim = true;

  if (columns.length > 0) {
    text = t('permits.editor.deleteTable.referenced', { name, columns: columns.join(', ') });
    blocked = true;
  } else if (asksUsage) {
    if (usage.isPending) {
      text = <span role="status">{t('permits.editor.deleteTable.checking')}</span>;
      blocked = true;
    } else if (usage.isError) {
      text = blockedText;
      blocked = true;
    } else {
      const entry = usage.data.tables.find((row) => row.code.toLowerCase() === table.code.toLowerCase());
      if (entry === undefined) {
        note = t('permits.editor.deleteTable.usageDraftOnly', { permits: usage.data.instanceCount });
      } else {
        text = blockedText;
        blocked = true;
        note = t('permits.editor.deleteTable.usagePublished', { permits: usage.data.instanceCount, rows: entry.rowCount });
        dim = false;
      }
    }
  }

  return (
    <ConfirmModal
      opened
      title={t('permits.editor.deleteTable.title', { name })}
      text={text}
      {...(note === undefined ? {} : { consequences: [{ text: note, note: dim }] })}
      verb={t('permits.editor.deleteTable.verb')}
      confirmDisabled={blocked}
      onConfirm={() => {
        onRemove(table.code);
        onClose();
      }}
      onClose={onClose}
    />
  );
}
