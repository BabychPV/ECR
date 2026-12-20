import type { CreateUserRequest } from '@/api/types';

/**
 * Body of the create-user request.
 *
 * ⛔ Extracted from the component as a SEPARATE function on purpose - just like the body of
 * project creation after `A7-56`. The defects lived exactly here, and all three were silent:
 *
 * `A7-60`: `initialPassword` was hard-coded `null`, while the handler requires a one-time
 * password for a local account (`ECR-CELL-0422`). Choosing "Local" + "Save"
 * ALWAYS gave `422` - a local account could not be created.
 *
 * `A7-61`: `roleCodes` was also `null`, i.e. the account was created **without any
 * role**, and there was nothing to assign one later. The account came out
 * functional-looking and powerless in reality.
 *
 * `A7-62`: there was no address either in the body or in the form, so `NotificationJob`
 * always got an empty list of recipients.
 *
 * ⚠ The one-time password GOES in the request - just as in sign-in and password change.
 * The server neither generates nor has it: returning a password in an API response is directly
 * forbidden (`D-11`, `FR-6.11`), and there is nowhere to email it - a newly
 * created account has no address yet. The risk of the administrator knowing the password
 * is removed by a mandatory change at first sign-in (`FR-6.18`).
 */
export function createUserBody(form: {
  userName: string;
  displayName: string;
  provider: string;
  sid: string;
  oneTimePassword: string;
  email: string;
  roleCodes: string[];
}): CreateUserRequest {
  const local = form.provider === 'Local';

  return {
    userName: form.userName.trim(),
    displayName: form.displayName.trim().length === 0 ? null : form.displayName.trim(),
    provider: form.provider,

        // ⚠ The SID is needed specifically for a domain account: by it, not by name, the server
        // recognizes the user after a rename in the directory.
    sid: form.provider === 'Windows' && form.sid.trim().length > 0 ? form.sid.trim() : null,

    initialPassword: local ? form.oneTimePassword : null,
    roleCodes: form.roleCodes.length === 0 ? null : form.roleCodes,
    email: form.email.trim().length === 0 ? null : form.email.trim(),
  };
}
