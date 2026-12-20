import { useState, type JSX } from 'react';
import { Button, Group, Modal, PasswordInput, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import type { UserView } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { passwordToggleProps } from '@/shared/ui/a11yLabels';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { LockReasonMaxLength, correctWindowsSid, lockUser, resetUserPassword, unlockUser } from './userAdminApi';

// The same toggle button as in the user creation form (`Q-260`).
// ✎ `X-26`: props — `a11yLabels.passwordToggleProps()` (catalogue + fallback literal).

/**
 * Reasons for which the server rejects the new password ITSELF (`PasswordPolicyCheck`, S15).
 *
 * ⚠ The list is closed, not "any `err.ECR-PWD-0422.*`": another refusal with
 * the same code does not concern the entered password and goes to the banner.
 */
const PasswordPolicyKeys: ReadonlySet<string> = new Set([
  'err.ECR-PWD-0422.tooShort',
  'err.ECR-PWD-0422.containsUserName',
  'err.ECR-PWD-0422.tooCommon',
  'err.ECR-PWD-0422.sameAsCurrent',
]);

/**
 * Password policy refusal (too short, contains the name, common, current) —
 * the only one that belongs to the FIELD, not to the dialog.
 *
 * ⚠ Distinguished by code and `messageKey`, not by text: the text is localised.
 */
export function isPasswordPolicyRefusal(error: unknown): boolean {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-PWD-0422') {
    return false;
  }

  const key = error.problem.extensions2?.['messageKey'];
  return typeof key === 'string' && PasswordPolicyKeys.has(key);
}

type LockAction = 'lock' | 'unlock';

/**
 * Administrator actions on another person's account (`BE-12`): block,
 * unblock, reset password.
 *
 * ⛔ Own row has no buttons: the server would refuse with `cannotTargetSelf`,
 * and one's own password is changed through `auth/change-password`.
 *
 * ⚠ "Reset password" — only for `provider === 'Local'`: the password of a domain
 * account is kept by the domain, and the server refuses with `domainPasswordReset`.
 *
 * ⛔ `X5-01`: "Fix SID" — only a domain account that has NOT yet logged in. The SID
 * is typed by hand at creation, and an error in one digit occupied the person's
 * login name forever (their Windows login is refused with `windowsSidMismatch`). After the
 * first login the SID is confirmed by the domain, and the server does not change it.
 */
export function UserAdminActions({ user }: { user: UserView }): JSX.Element | null {
  const session = useSession();
  const queryClient = useQueryClient();

  const [lockAction, setLockAction] = useState<LockAction | null>(null);
  const [reasonTooLong, setReasonTooLong] = useState(false);
  const [resetting, setResetting] = useState(false);
  const [password, setPassword] = useState('');
  const [correctingSid, setCorrectingSid] = useState(false);
  const [sid, setSid] = useState('');

  const refresh = (): Promise<void> => queryClient.invalidateQueries({ queryKey: ['users'] });

  // ⚠ `meta.handled`: the refusal is shown by the row itself (`ErrorAlert`), not by the
  // safety net — "last administrator" is an answer on the merits.
  const lock = useMutation<void, Error, { action: LockAction; reason: string }>({
    meta: { handled: true },
    mutationFn: ({ action, reason }) =>
      action === 'lock' ? lockUser(user.id, reason) : unlockUser(user.id, reason),
    onSuccess: async (_, { action }) => {
      await refresh();
      showDone(t(action === 'lock' ? 'security.userLocked' : 'security.userUnlocked'));
    },
    onSettled: () => setLockAction(null),
  });

  // ⛔ The password is NOT a mutation variable: `mutate(password)` would put it into
  // `mutation.state.variables`, i.e. into the query cache, from where it is read by
  // devtools. `mutationFn` takes it from the closure, and `gcTime: 0` removes
  // the mutation record right after completion.
  const reset = useMutation<void, Error>({
    meta: { handled: true },
    gcTime: 0,
    mutationFn: () => resetUserPassword(user.id, password),
    onSuccess: async () => {
      closeReset();
      await refresh();
      showDone(t('security.passwordResetDone'));
    },
  });

  // ⚠ `meta.handled`: the refusal (not a SID, SID taken, record has already logged in) concerns
  // the entered value — shown in the dialog, not by the safety net.
  const fixSid = useMutation<void, Error>({
    meta: { handled: true },
    mutationFn: () => correctWindowsSid(user.id, sid.trim()),
    onSuccess: async () => {
      closeSid();
      await refresh();
      showDone(t('security.sidCorrected'));
    },
  });
  // ⚠ FR-14.26: spinner only after the threshold; a repeat while the request is in flight is held back by the handler.
  const fixSidLoading = usePendingLoading(fixSid.isPending);

  function closeSid(): void {
    setCorrectingSid(false);
    setSid('');
    fixSid.reset();
  }

  // ⛔ The field is cleared on EVERY close — both cancel and success: a password
  // left in state would surface at the next opening for a different row.
  function closeReset(): void {
    setResetting(false);
    setPassword('');
    reset.reset();
  }

  const self = session.data?.userId;

  // ⛔ L9-18: under simulation the server rejects any write (`ECR-SIM-0403`) — no actions.
  if (
    session.data?.isSimulation === true ||
    !can(session.data, 'Security.ManageUsers') ||
    self === undefined ||
    self === user.id
  ) {
    return null;
  }

  const openLock = (action: LockAction): void => {
    lock.reset();
    setReasonTooLong(false);
    setLockAction(action);
  };

  const tooShort = isPasswordPolicyRefusal(reset.error);
  const tooShortText = tooShort ? (problemText(reset.error).detail ?? problemText(reset.error).title) : null;

  return (
    <>
      {/* ⚠ The visible text is short, and the accessible name includes the name: in the button
          list a screen reader would otherwise hear a dozen identical "Lock" with no row. */}
      <Group gap="xs" wrap="nowrap">
        {user.isLockedOut ? (
          <Button size="xs" variant="subtle"
            aria-label={t('security.unlockUserNamed', { userName: user.userName })}
            onClick={() => openLock('unlock')}
          >
            {t('security.unlockUser')}
          </Button>
        ) : (
          <Button size="xs" variant="subtle" color="statusError"
            aria-label={t('security.lockUserNamed', { userName: user.userName })}
            onClick={() => openLock('lock')}
          >
            {t('security.lockUser')}
          </Button>
        )}
        {user.provider === 'Local' && (
          <Button size="xs" variant="subtle"
            aria-label={t('security.resetPasswordNamed', { userName: user.userName })}
            onClick={() => setResetting(true)}
          >
            {t('security.resetPassword')}
          </Button>
        )}
        {user.provider === 'Windows' && user.lastSignInAt === null && (
          <Button size="xs" variant="subtle"
            aria-label={t('security.correctSidNamed', { userName: user.userName })}
            onClick={() => setCorrectingSid(true)}
          >
            {t('security.correctSid')}
          </Button>
        )}
      </Group>

      {/* Lock/unlock refusal — under the row buttons: the dialog is closed, repeating the
          same action would give the same response. */}
      <ErrorAlert error={lock.error} />

      <ReasonModal
        opened={lockAction !== null}
        title={`${t(lockAction === 'unlock' ? 'security.unlockUser' : 'security.lockUser')} · ${user.userName}`}
        label={t('workflow.reason')}
        // ⚠ `ReasonModal` has no upper bound (shared component), so
        // an overrun is caught in `onConfirm` and shown right there, in the field description.
        description={
          reasonTooLong
            ? t('security.reasonTooLong', { max: LockReasonMaxLength })
            : t('security.lockReasonHint', { max: LockReasonMaxLength })
        }
        confirmLabel={t(lockAction === 'unlock' ? 'security.unlockUser' : 'security.lockUser')}
        isPending={lock.isPending}
        onConfirm={(reason) => {
          if (lockAction === null) return;
          if (reason.length > LockReasonMaxLength) {
            setReasonTooLong(true);
            return;
          }
          lock.mutate({ action: lockAction, reason });
        }}
        onClose={() => setLockAction(null)}
      />

      <Modal
        opened={resetting}
        onClose={closeReset}
        title={`${t('security.resetPassword')} · ${user.userName}`}
      >
        <form
          onSubmit={(event) => {
            event.preventDefault();
            if (password.length > 0) reset.mutate();
          }}
        >
          <Stack gap="sm">
            <Text size="sm">{t('security.resetPasswordHint')}</Text>

            {/* ⚠ There is no confirmation field: the password is one-time, the owner will change it
                at first login, and the visibility toggle lets one verify what was typed. */}
            <PasswordInput
              label={t('security.newPassword')}
              autoComplete="new-password"
              value={password}
              onChange={(event) => setPassword(event.currentTarget.value)}
              error={tooShortText}
              visibilityToggleButtonProps={passwordToggleProps()}
              data-autofocus
            />

            {/* The remaining refusals — as a banner; `tooShort` is already under the field. */}
            {!tooShort && <ErrorAlert error={reset.error} />}

            <Group justify="flex-end">
              <Button variant="default" onClick={closeReset}>
                {t('common.cancel')}
              </Button>
              <Button type="submit" disabled={password.length === 0} loading={reset.isPending}>
                {t('security.resetPassword')}
              </Button>
            </Group>
          </Stack>
        </form>
      </Modal>

      <Modal
        opened={correctingSid}
        onClose={closeSid}
        title={`${t('security.correctSid')} · ${user.userName}`}
      >
        <form
          onSubmit={(event) => {
            event.preventDefault();
            if (sid.trim().length > 0 && !fixSid.isPending) fixSid.mutate();
          }}
        >
          <Stack gap="sm">
            <Text size="sm">{t('security.correctSidHint')}</Text>

            <TextInput
              label={t('security.sidLabel')}
              placeholder="S-1-5-21-…"
              autoComplete="off"
              spellCheck={false}
              value={sid}
              onChange={(event) => setSid(event.currentTarget.value)}
              data-autofocus
            />

            <ErrorAlert error={fixSid.error} />

            <Group justify="flex-end">
              <Button variant="default" onClick={closeSid}>
                {t('common.cancel')}
              </Button>
              <Button type="submit" disabled={sid.trim().length === 0} loading={fixSidLoading}>
                {t('security.correctSid')}
              </Button>
            </Group>
          </Stack>
        </form>
      </Modal>
    </>
  );
}
