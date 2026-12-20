import { useState, type JSX } from 'react';
import { Alert, Button, MultiSelect, PasswordInput, Select, Text, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { RoleView, UserIdResponse } from '@/api/types';
import { createUserBody } from '@/features/security/createUserBody';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, fieldProblem, FormModal } from '@/shared/ui/FormModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { passwordToggleProps } from '@/shared/ui/a11yLabels';
import { hasText, t } from '@/shared/i18n';
import { useOpenGeneration } from '@/features/security/useOpenGeneration';

// ✎ `X-26`: props of the password visibility toggle (`Q-260`) — `a11yLabels.passwordToggleProps()`:
// a label from the catalog with an English fallback, not a literal for all languages.

interface CreateUserModalProps {
  opened: boolean;
  onClose: () => void;
  roles: RoleView[];
  rolesError: Error | null;
  onRetry: () => void;
}

/**
 * "New user" dialog.
 *
 * ⛔ The same defect as "New role" (`CreateRoleModal.tsx`): the draft was
 * the state of `SecurityPage`, and every character re-rendered the page. Now
 * the draft is in `CreateUserForm`, and the reset on Cancel/close (audit pass 5)
 * is structural: every opening mounts a new form (`useOpenGeneration`).
 *
 * ⛔ Local users are created only here (`A7-42`). The one-time password is
 * ENTERED by the administrator (`A7-60`): the server does not generate it, returning the password in
 * an API response is forbidden (`D-11`, `FR-6.11`), and the mandatory change at
 * first sign-in (`FR-6.18`) makes it truly one-time.
 */
export function CreateUserModal({ opened, onClose, roles, rolesError, onRetry }: CreateUserModalProps): JSX.Element {
  const generation = useOpenGeneration(opened);

  return (
    <FormModal opened={opened} onClose={onClose} title={t('security.createUser')}>
      <CreateUserForm
        key={generation}
        opened={opened}
        onClose={onClose}
        roles={roles}
        rolesError={rolesError}
        onRetry={onRetry}
      />
    </FormModal>
  );
}

function CreateUserForm({ opened, onClose, roles, rolesError, onRetry }: CreateUserModalProps): JSX.Element {
  const queryClient = useQueryClient();
  const [userName, setUserName] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [provider, setProvider] = useState('Windows');
  const [sid, setSid] = useState('');
  const [oneTimePassword, setOneTimePassword] = useState('');
  const [email, setEmail] = useState('');
  const [newUserRoles, setNewUserRoles] = useState<string[]>([]);

  // ✎ AC-2/C-03 (tester 06.12): the server's refusal about what was entered is shown under the field, not as a toast after Save.
  // `form` — a refusal the server did not bind to any field: as a line above the form, not under an arbitrary field.
  const [errors, setErrors] = useState<Partial<Record<UserField | 'form', string | undefined>>>({});
  const clear = (field: UserField): void => setErrors((current) => ({ ...current, [field]: undefined, form: undefined }));

  const createUser = useMutation({
    mutationFn: () =>
      apiFetch<UserIdResponse>('/api/v1/users', {
        method: 'POST',
        // ⛔ Composition of the body is a separate pure function (`createUserBody`): that is
        // where `A7-60`, `A7-61` and `A7-62` lived.
        body: JSON.stringify(
          createUserBody({
            userName,
            displayName,
            provider,
            sid,
            oneTimePassword,
            email,
            roleCodes: newUserRoles,
          }),
        ),
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['users'] });
      onClose();
      showDone(t('security.userCreated'));
    },
    onError: (error) => {
      const problem = fieldProblem(error);
      if (problem === null) {
        showApiError(error);

        return;
      }
      setErrors({ [fieldOf(problem.code, problem.messageKey, problem.field) ?? 'form']: problem.message });
    },
  });

  // ✎ C-03: the password rule is visible BEFORE Save (field description) and on the disabled button, not only via the refusal toast.
  const passwordShort = provider === 'Local' && oneTimePassword.length < PasswordMinLength;
  const blocked = userName.trim().length === 0 || passwordShort || rolesError !== null;
  const blockedReason = !blocked
    ? null
    : userName.trim().length === 0
      ? hasText('security.loginRequired') ? t('security.loginRequired') : 'Enter the login first.'
      : passwordShort
        ? t('password.policy')
        : null;

  return (
    <>
      {errors.form !== undefined && (
        <Alert color="statusError" mb="sm" data-testid="form-error">
          {errors.form}
        </Alert>
      )}
      <Select
        label={t('security.kind')}
        description={t('security.kindHint')}
        data={['Windows', 'Local']}
        value={provider}
        onChange={(value) => setProvider(value ?? 'Windows')}
        allowDeselect={false}
      />

      <TextInput
        mt="sm"
        label={t('security.login')}
        value={userName}
        error={errors.userName}
        onChange={(event) => {
          setUserName(event.currentTarget.value);
          clear('userName');
        }}
        data-autofocus
      />

      <TextInput
        mt="sm"
        label={t('security.name')}
        value={displayName}
        onChange={(event) => setDisplayName(event.currentTarget.value)}
      />

      {provider === 'Windows' && (
        <TextInput
          mt="sm"
          label={t('security.sid')}
          description={t('security.sidHint')}
          value={sid}
          error={errors.sid}
          onChange={(event) => {
            setSid(event.currentTarget.value);
            clear('sid');
          }}
        />
      )}

      {provider === 'Local' && (
        <>
          <PasswordInput
            mt="sm"
            label={t('security.oneTimePassword')}
            description={`${t('password.policy')} ${t('security.oneTimePasswordHint')}`}
            value={oneTimePassword}
            error={errors.password}
            onChange={(event) => {
              setOneTimePassword(event.currentTarget.value);
              clear('password');
            }}
            visibilityToggleButtonProps={passwordToggleProps()}
          />
          <Text size="xs" c="dimmed" mt="xs">
            {t('security.localHint')}
          </Text>
        </>
      )}

      {/* ⛔ Address: without it notifications reach nobody (`ФВ-12`). */}
      <TextInput
        mt="sm"
        label={t('security.email')}
        description={t('security.emailHint')}
        value={email}
        error={errors.email}
        onChange={(event) => {
          setEmail(event.currentTarget.value);
          clear('email');
        }}
      />

      {/* ⛔ Roles are set IMMEDIATELY: an account with no roles looks
          functional and can do nothing. */}
      <ErrorAlert error={rolesError} onRetry={onRetry} />
      <MultiSelect
        mt="sm"
        label={t('security.roles')}
        description={t('security.rolesHint')}
        data={roles.map((r) => r.code)}
        value={newUserRoles}
        onChange={setNewUserRoles}
        searchable
      />

      <DialogFooter mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        <DisabledReason reason={blockedReason}>
          <Button
            data-dialog-primary
            // ⛔ Roles did not arrive — we do not save: an empty list here is not
            // a choice but a failure of the reference data.
            disabled={blocked}
            loading={createUser.isPending}
            onClick={() => {
              // ⛔ B145b: a closing dialog (still ~200 ms in the DOM, the form with the same values) and a request
              // in flight do not create a second one — probe: the second click sent a second `POST /users` with the same body.
              if (!opened || createUser.isPending) return;

              createUser.mutate();
            }}
          >
            {t('common.save')}
          </Button>
        </DisabledReason>
      </DialogFooter>
    </>
  );
}

/** Minimum password length — the same as in `password.policy` and the server's `PasswordPolicyCheck`; the server is the last line. */
const PasswordMinLength = 12;

type UserField = 'userName' | 'sid' | 'password' | 'email';

/** Which field a server refusal lands under: by field, key or code; `null` — the field is unknown (a line above the form). */
function fieldOf(code: string, messageKey: string | null, field: string | null): UserField | null {
  const hint = `${field ?? ''} ${messageKey ?? ''}`.toLowerCase();
  if (code.startsWith('ECR-PWD') || hint.includes('password')) return 'password';
  if (hint.includes('email')) return 'email';
  if (hint.includes('sid')) return 'sid';
  if (hint.includes('username') || hint.includes('login')) return 'userName';

  return null;
}
