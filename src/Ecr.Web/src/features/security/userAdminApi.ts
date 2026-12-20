import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

// ⚠ Straight from the schema: `api/types.ts` is a shared file outside the bounds of this subtask.
type ResetPasswordRequest = components['schemas']['ResetPasswordRequest'];
type UserLockRequest = components['schemas']['UserLockRequest'];
type CorrectWindowsSidRequest = components['schemas']['CorrectWindowsSidRequest'];

/** Bound of the block/unblock reason — the same as on the server (`UserLockRequest`). */
export const LockReasonMaxLength = 400;

/**
 * Account administration (`BE-12`): three actions, all `204` with no body.
 *
 * ⛔ The password goes ONLY in the `POST` body: not in the address (proxy logs and browser
 * history), not in the request key (the `react-query` cache). The response does not
 * return it — the server does not generate it.
 */
export function resetUserPassword(userId: number, newPassword: string): Promise<void> {
  return apiFetch<void>(`/api/v1/users/${userId}/reset-password`, {
    method: 'POST',
    body: JSON.stringify({ newPassword } satisfies ResetPasswordRequest),
  });
}

export function lockUser(userId: number, reason: string): Promise<void> {
  return apiFetch<void>(`/api/v1/users/${userId}/lock`, {
    method: 'POST',
    body: JSON.stringify({ reason } satisfies UserLockRequest),
  });
}

export function unlockUser(userId: number, reason: string): Promise<void> {
  return apiFetch<void>(`/api/v1/users/${userId}/unlock`, {
    method: 'POST',
    body: JSON.stringify({ reason } satisfies UserLockRequest),
  });
}

/**
 * Fixing the SID of a domain account that has not signed in yet (`X5-01`): `204` with no body.
 *
 * ⚠ The server accepts only an unconfirmed SID (`lastSignInAt === null`); after
 * the first sign-in — `409 ECR-SEC-0409`.
 */
export function correctWindowsSid(userId: number, sid: string): Promise<void> {
  return apiFetch<void>(`/api/v1/users/${userId}/windows-sid`, {
    method: 'PUT',
    body: JSON.stringify({ sid } satisfies CorrectWindowsSidRequest),
  });
}
