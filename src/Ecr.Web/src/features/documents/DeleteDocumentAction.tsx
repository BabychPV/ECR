import { Suspense, useState, type JSX } from 'react';
import { Menu } from '@mantine/core';
import type { DocumentSummary } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * ✎ b18 D-132: the mutation and the confirmation dialog — a separate chunk (`DeleteDocumentHost`); the menu item stays in the route.
 * Loaded on first open, and in advance on hovering the item.
 */
const loadDeleteDocumentHost = () => import('./DeleteDocumentHost');
const DeleteDocumentHost = lazyPart(loadDeleteDocumentHost, DialogNotLoaded);

/** The permission under which the server accepts `DELETE /api/v1/documents/{id}`. */
export const DeleteDocumentPermission = 'Document.Delete';

/**
 * Whether the document, AS FAR AS THE CLIENT KNOWS IT, is a draft.
 *
 * ⚠ "As far as it knows" is not a caveat for the caveat's sake. The server considers
 * a document a draft when ALL its sheets are in `Draft` **and** there is no trace of
 * approval (`DraftDocumentDeletion.EnsureDraft`). The client does not see the second half:
 * a withdrawn sheet is `Draft` again, but the history remains. So `true`
 * here means "show the button", not "the deletion will pass" — the final answer
 * comes from the server, and we show its refusal with the reason.
 *
 * ⛔ A sheet that is not in `sheetStates` is `Draft`: the document page reads it
 * the same way (`?? 'Draft'`). Otherwise a document for which the server has not yet
 * created a state row would lose the button for no reason.
 */
export function isKnownDraft(
  sheetStates: Readonly<Record<string, string>>,
  sheetCodes: readonly string[],
): boolean {
  return (
    sheetCodes.every((code) => (sheetStates[code] ?? 'Draft') === 'Draft') &&
    Object.values(sheetStates).every((state) => state === 'Draft')
  );
}

interface DeleteDocumentActionArgs {
  readonly documentId: number;

  /** `undefined` — the document has not arrived yet: no button, because there is no name. */
  readonly document: DocumentSummary | undefined;

  /** Codes of the document's sheets for the chosen period (from the table list). */
  readonly sheetCodes: readonly string[];

  /** Whether the session has the `Document.Delete` permission. */
  readonly allowed: boolean;
}

interface DeleteDocumentAction {
  /**
   * The "More" menu item on the document page; `null` if there is no action.
   *
   * ⛔ A menu item, not a button in the action row: a rare and irreversible action does not
   * live among the daily ones — in the row it overflowed it and "fell out" onto
   * a separate row under the period field (human's screenshot, 1290 px). A menu in the row
   * takes exactly one place, whatever is inside it.
   */
  readonly menuItem: JSX.Element | null;

  /**
   * Confirmation. ⚠ SEPARATE from the item: a dropdown menu unmounts its content
   * as soon as it closes, and it closes by the click on the item itself — a dialog
   * inside the item would disappear along with the menu.
   */
  readonly dialog: JSX.Element | null;

  /** The server refusal banner — under the header; `null` if there was no refusal. */
  readonly refusal: JSX.Element | null;
}

/**
 * The "Delete draft document" action on the document page.
 *
 * ⚠ The hook returns THREE nodes (item, dialog, refusal), not one component, and this is a decision about placement, not
 * about style. The item lives in the page's "More" menu (`DocumentMoreMenu`), and
 * the refusal is an `ErrorAlert` banner with the reason, code and correlation, which has no place in the
 * button row. A banner cannot be put into `ConfirmModal`: its `text`
 * is wrapped in `<Text>` (`<p>`), and `Alert` is a `<div>`, i.e. invalid
 * nesting. After a refusal the dialog closes, the banner stays on the page
 * until the person opens the dialog again.
 *
 * ⛔ A refusal is shown with the server's REASON, not "failed": `409
 * ECR-DOC-0409` says WHY the document is not a draft (`deleteNotDraft` with the sheet and
 * state or `deleteHasHistory`), `403` — that there is no write grant to the project.
 * The text arrives already localized (`messageKey`), it is parsed by
 * `ErrorAlert` → `problemText` — the single place in the whole application.
 */
export function useDeleteDocumentAction({
  documentId,
  document,
  sheetCodes,
  allowed,
}: DeleteDocumentActionArgs): DeleteDocumentAction {
  const [opened, setOpened] = useState(false);
  const [everOpened, setEverOpened] = useState(false);
  if (opened && !everOpened) setEverOpened(true);
  const [error, setError] = useState<unknown>(null);

  const name =
    document === undefined
      ? ''
      : localized(document.nameL10n).length > 0
        ? `${localized(document.nameL10n)} · ${document.businessKey}`
        : document.businessKey;

  const shown =
    allowed && document !== undefined && isKnownDraft(document.sheetStates, sheetCodes);

  const menuItem = shown ? (
    <Menu.Item
      color="statusError"
      data-delete-document=""
      onClick={() => setOpened(true)}
      onPointerEnter={() => preloadPart(loadDeleteDocumentHost)}
    >
      {t('documents.delete')}
    </Menu.Item>
  ) : null;

  const dialog =
    shown && everOpened ? (
      <Suspense fallback={null}>
        <DeleteDocumentHost
          documentId={documentId}
          name={name}
          opened={opened}
          onClose={() => setOpened(false)}
          onError={setError}
        />
      </Suspense>
    ) : null;

  // ⚠ No `onRetry`: "retry" here would mean deleting again WITHOUT
  // confirmation. The banner is cleared by the next opening of the dialog (mutation reset in the host).
  const refusal = error === null ? null : <ErrorAlert error={error} />;

  return { menuItem, dialog, refusal };
}
