import { useEffect, useState, type JSX } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { DocumentSummary } from '@/api/types';
import { problemText } from '@/shared/ui/problemText';
import { showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { BusinessKeyMaxLength, changeDocumentBusinessKey } from './documentActionsApi';
import { BusinessKeyChangeDialog } from './BusinessKeyChangeDialog';

/*
 * ✎ b18 D-132: the mutation, form fields and the key-change dialog — a separate chunk (`BusinessKeyChangeAction` leaves in the route only
 * the menu item and the "opened" flag). Loaded with the first opening (on hover over the item — in advance).
 */

/** `422 rekeyKeyInvalid` — under the key field, not a banner: the person can fix it at once. */
function isRekeyKeyInvalid(error: unknown): boolean {
  return (
    error instanceof EcrApiError
    && error.problem.errorCode === 'ECR-DOC-0422'
    && error.problem.extensions2?.['messageKey'] === 'err.ECR-DOC-0422.rekeyKeyInvalid'
  );
}

/** `422 rekeyReasonRequired` — under the reason field. */
function isRekeyReasonRequired(error: unknown): boolean {
  return (
    error instanceof EcrApiError
    && error.problem.errorCode === 'ECR-DOC-0422'
    && error.problem.extensions2?.['messageKey'] === 'err.ECR-DOC-0422.rekeyReasonRequired'
  );
}

/**
 * `409 rekeyStale`: the current key on the server is no longer the one the person saw —
 * someone changed it first.
 *
 * ⚠ The only refusal after which the form can NOT simply be repeated: the value
 * `expectedBusinessKey` the request went with is stale, not invalid.
 */
function isRekeyStale(error: unknown): boolean {
  return (
    error instanceof EcrApiError
    && error.problem.errorCode === 'ECR-DOC-0409'
    && error.problem.extensions2?.['messageKey'] === 'err.ECR-DOC-0409.rekeyStale'
  );
}

export interface BusinessKeyChangeHostProps {
  readonly documentId: number;
  readonly document: DocumentSummary;
  /** Period — part of the document cache key (R-A6), needed for invalidation. */
  readonly periodKey: number;
  readonly opened: boolean;
  readonly onClose: () => void;
  /** The `rekeyStale` refusal (or `null`) — the banner is drawn by the owner, AFTER the dialog closes. */
  readonly onRefusal: (error: unknown) => void;
}

export default function BusinessKeyChangeHost({
  documentId,
  document,
  periodKey,
  opened,
  onClose,
  onRefusal,
}: BusinessKeyChangeHostProps): JSX.Element {
  const queryClient = useQueryClient();
  const [newKey, setNewKey] = useState('');
  const [reason, setReason] = useState('');

  const change = useMutation({
    mutationFn: () =>
      changeDocumentBusinessKey({
        documentId,
        businessKey: newKey.trim(),
        expectedBusinessKey: document.businessKey,
        reason: reason.trim(),
      }),
    onSuccess: async () => {
      onClose();

      // ⚠ The document list also shows the business key (`DocumentsPage`) —
      // the shared prefix `['documents']` refreshes both it and the summary above it
      // (the same technique as `useDocumentListSummary`).
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['document', documentId, periodKey] }),
        queryClient.invalidateQueries({ queryKey: ['documents'] }),
      ]);

      showDone(t('documents.keyChanged'));
    },
    onError: async (error) => {
      // ⚠ ONLY `rekeyStale` closes the dialog and re-reads the document: the current
      // key on the server is no longer the one the request went with — there is nothing to send the same
      // form again with until the person sees the new key.
      if (isRekeyStale(error)) {
        onClose();
        await queryClient.invalidateQueries({ queryKey: ['document', documentId, periodKey] });
      }
    },
  });

  const { reset: resetChange } = change;

  // ⚠ Fields are cleared on EVERY open — the same technique as
  // `ReasonModal`/`TestDataSourceModal`: a reason or key left over from
  // the previous attempt is especially dangerous here, because it goes into the audit of the business
  // key change.
  useEffect(() => {
    if (opened) {
      setNewKey('');
      setReason('');
      resetChange();
    }
  }, [opened, resetChange]);

  const stale = isRekeyStale(change.error) ? change.error : null;
  useEffect(() => {
    onRefusal(stale);
  }, [stale, onRefusal]);

  const currentKey = document.businessKey;
  const trimmedKey = newKey.trim();
  const trimmedReason = reason.trim();

  const keyValid =
    trimmedKey.length > 0 && trimmedKey.length <= BusinessKeyMaxLength && trimmedKey !== currentKey;
  const reasonValid = trimmedReason.length > 0;
  const canSubmit = keyValid && reasonValid && !change.isPending;

  const shownProblem = change.error !== null ? problemText(change.error) : null;

  const keyServerError = isRekeyKeyInvalid(change.error)
    ? (shownProblem?.detail ?? shownProblem?.title ?? null)
    : null;

  const reasonServerError = isRekeyReasonRequired(change.error)
    ? (shownProblem?.detail ?? shownProblem?.title ?? null)
    : null;

  // Other refusals (duplicate/locked, or something entirely different — 403/404/500):
  // a banner under the fields, the form stays on screen.
  const dialogBannerError =
    change.error !== null && !isRekeyStale(change.error) && keyServerError === null && reasonServerError === null
      ? change.error
      : null;

  return (
    <BusinessKeyChangeDialog
      opened={opened}
      onClose={onClose}
      newKey={newKey}
      onNewKeyChange={setNewKey}
      reason={reason}
      onReasonChange={setReason}
      keyError={keyServerError}
      reasonError={reasonServerError}
      bannerError={dialogBannerError}
      canSubmit={canSubmit}
      isPending={change.isPending}
      onConfirm={() => change.mutate()}
    />
  );
}
