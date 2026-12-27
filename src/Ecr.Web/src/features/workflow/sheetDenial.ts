import { notifications } from '@mantine/notifications';
import { EcrApiError } from '@/api/client';
import { hasText, t } from '@/shared/i18n';
import { notificationCloseButtonProps, showApiError } from '@/shared/ui/notify';

/**
 * Workflow failures that name a sheet (`ECR-ACCS-0403`).
 *
 * ⛔ A2-08 (= A1-10, acceptance №2): the server assembles these sentences from the catalog and
 * substitutes a NUMBER into `{sheetDefId}` — "Sheet 2 cannot be approved…". The
 * sheet name in the user's language is not in the handler (only the id), and pulling it in
 * would mean a new port in three handlers. The screen does have the name — so the sentence
 * is recomposed here from THE SAME catalog string (`messageKey`), with the same
 * substitutions, only the name instead of the id. The server and the contract are not
 * changed; the API consumer still receives the id.
 */
const SheetDenialKeys: ReadonlySet<string> = new Set([
  'err.ECR-ACCS-0403.submitDenied',
  'err.ECR-ACCS-0403.approveDenied',
  'err.ECR-ACCS-0403.reopenDenied',
]);

/**
 * Failure text with the sheet name (no name — with the id); `null` — this is another failure,
 * and it is shown by the ordinary `showApiError`.
 *
 * ⚠ The reason is not the server's raw `reason`: see `denialReasonText`.
 *
 * @param error The failure from the mutation.
 * @param sheetName The sheet name in the interface language.
 */
export function sheetDenialText(error: unknown, sheetName: string | null | undefined): string | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-ACCS-0403') return null;

  const extensions = error.problem.extensions2 ?? {};
  const key = extensions['messageKey'];
  if (typeof key !== 'string' || !SheetDenialKeys.has(key) || !hasText(key)) return null;

  const params: Record<string, string> = {};
  for (const [param, value] of Object.entries(extensions)) {
    if (typeof value === 'string') params[param] = value;
  }

  // PM-PASS-A-P3 p.7: the sheet name may be absent (the tab is not loaded yet) - then the id from the response remains,
  // as on the server, but the REASON is still substituted below: otherwise `showApiError` would show text about the cell.
  const name = sheetName?.trim() ?? '';
  if (name.length > 0) {
    params['sheetDefId'] = name; // The quotes stand in the text of the catalog.
  } else if ((params['sheetDefId'] ?? '').length === 0) {
    return null;
  }

  const reason = denialReasonText(DenialActions[key] ?? 'approve', extensions);
  if (reason === null) return null;
  params['reason'] = reason;

  return t(key, params);
}

type DenialAction = 'submit' | 'approve' | 'reopen';

const DenialActions: Readonly<Record<string, DenialAction>> = {
  'err.ECR-ACCS-0403.submitDenied': 'submit',
  'err.ECR-ACCS-0403.approveDenied': 'approve',
  'err.ECR-ACCS-0403.reopenDenied': 'reopen',
};

/** Reasons that the catalog phrases as about a CELL EDIT - they are misleading for sheet actions. */
const GrantReasonKeys: ReadonlySet<string> = new Set(['deny.NoGrant', 'deny.InsufficientGrantLevel']);

/** Server reason name (`EditDenyReason`) - only Latin letters, no dots. */
const ReasonName = /^[A-Za-z]+$/;

/**
 * Failure reason in human language; `null` - there is not even a generalized text in the catalog.
 *
 * ⚠ Never returns a raw identifier. Order:
 * 1) the `reasonKey` key from the response, and when there is none (reopenDenied) - `deny.<reason>` by the reason name;
 * 2) ✎ D4: grant reasons (`NoGrant`, `InsufficientGrantLevel`) are replaced with the action's own text
 *    `deny.<action>.NoRight`: the person lacks the right for the action, not for editing a cell;
 * 3) action-specific `deny.<action>.<Reason>` (e.g. `deny.reopen.BusinessRule`);
 * 4) the general catalog string by key;
 * 5) `deny.reason.Unknown`.
 */
function denialReasonText(action: DenialAction, extensions: Record<string, unknown>): string | null {
  const rawKey = extensions['reasonKey'];
  const rawReason = extensions['reason'];

  let reasonKey: string | null = null;
  if (typeof rawKey === 'string' && rawKey.length > 0) {
    reasonKey = rawKey;
  } else if (typeof rawReason === 'string' && ReasonName.test(rawReason)) {
    reasonKey = `deny.${rawReason}`;
  }

  if (reasonKey !== null) {
    if (GrantReasonKeys.has(reasonKey)) {
      const own = NoRightTexts[action];
      if (hasText(own.key)) return own.text().replace(/\.+$/, '');
    }

    const specific = SpecificTexts[`${action}:${reasonKey}`];
    if (specific !== undefined && hasText(specific.key)) return specific.text().replace(/\.+$/, '');

    if (hasText(reasonKey)) return t(reasonKey).replace(/\.+$/, '');
  }

  return hasText('deny.reason.Unknown') ? t('deny.reason.Unknown') : null;
}

// Keys are LITERALS in `t(...)`: the EndpointCoverageTests guard sees them in the seed, not through a variable.
interface DenialText {
  readonly key: string;
  readonly text: () => string;
}

const NoRightTexts: Readonly<Record<DenialAction, DenialText>> = {
  submit: { key: 'deny.submit.NoRight', text: () => t('deny.submit.NoRight') },
  approve: { key: 'deny.approve.NoRight', text: () => t('deny.approve.NoRight') },
  reopen: { key: 'deny.reopen.NoRight', text: () => t('deny.reopen.NoRight') },
};

/** Reasons that have their own text for an action instead of the general `deny.<Reason>`; key - `action:reasonKey`. */
const SpecificTexts: Readonly<Record<string, DenialText>> = {
  'reopen:deny.BusinessRule': { key: 'deny.reopen.BusinessRule', text: () => t('deny.reopen.BusinessRule') },
};

/**
 * Shows an action failure on a sheet: with the name, if it is a failure about a sheet,
 * otherwise — as `showApiError`.
 *
 * @param error The failure from the mutation.
 * @param sheetName The sheet name in the interface language.
 */
export function showSheetError(error: unknown, sheetName: string | null | undefined): void {
  const text = sheetDenialText(error, sheetName);
  if (text === null) {
    showApiError(error);
    return;
  }

  notifications.show({
    color: 'statusError',
    message: text,
    closeButtonProps: notificationCloseButtonProps,
  });
}
