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

// ✎ `X-26`: пропи тумблера видимості пароля (`Q-260`) — `a11yLabels.passwordToggleProps()`:
// напис із каталогу з англійським запасним, а не літерал для всіх мов.

interface CreateUserModalProps {
  opened: boolean;
  onClose: () => void;
  roles: RoleView[];
  rolesError: Error | null;
  onRetry: () => void;
}

/**
 * Діалог «New user».
 *
 * ⛔ Той самий дефект, що й «New role» (`CreateRoleModal.tsx`): чернетка була
 * станом `SecurityPage`, і кожен символ перерендерював сторінку. Тепер
 * чернетка — у `CreateUserForm`, а скидання при Cancel/закритті (аудит-пас 5)
 * структурне: кожне відкриття монтує нову форму (`useOpenGeneration`).
 *
 * ⛔ Локальні користувачі заводяться лише тут (`A7-42`). Разовий пароль
 * ВВОДИТЬ адміністратор (`A7-60`): сервер його не генерує, повернути пароль у
 * відповіді API заборонено (`D-11`, `ФВ-6.11`), а обов'язкова зміна при
 * першому вході (`ФВ-6.18`) робить його справді разовим.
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

  // ✎ AC-2/C-03 (тестер 06.12): відмову про введене сервер показує під полем, а не тостом після Save.
  // `form` — відмова, яку сервер не прив'язав до жодного поля: рядком над формою, а не під довільним полем.
  const [errors, setErrors] = useState<Partial<Record<UserField | 'form', string | undefined>>>({});
  const clear = (field: UserField): void => setErrors((current) => ({ ...current, [field]: undefined, form: undefined }));

  const createUser = useMutation({
    mutationFn: () =>
      apiFetch<UserIdResponse>('/api/v1/users', {
        method: 'POST',
        // ⛔ Склад тіла — окремою чистою функцією (`createUserBody`): саме
        // там жили `A7-60`, `A7-61` і `A7-62`.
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

  // ✎ C-03: правило пароля видно ДО Save (опис поля) і на вимкненій кнопці, а не лише тостом відмови.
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

      {/* ⛔ Адреса: без неї сповіщення не надходять нікому (`ФВ-12`). */}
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

      {/* ⛔ Ролі задаються ОДРАЗУ: обліковий запис без жодної ролі виглядає
          працездатним і не може нічого. */}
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
            // ⛔ Ролі не приїхали — не зберігаємо: порожній перелік тут не
            // вибір, а відмова довідника.
            disabled={blocked}
            loading={createUser.isPending}
            onClick={() => {
              // ⛔ B145b: діалог, що закривається (ще ~200 мс у DOM, форма з тими самими значеннями), і запит
              // у польоті не створюють удруге — зонд: другий клік слав другий `POST /users` з тим самим тілом.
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

/** Мінімальна довжина пароля — та сама, що в `password.policy` і серверному `PasswordPolicyCheck`; сервер — остання лінія. */
const PasswordMinLength = 12;

type UserField = 'userName' | 'sid' | 'password' | 'email';

/** Під яке поле лягає відмова сервера: за полем, ключем або кодом; `null` — поле невідоме (рядок над формою). */
function fieldOf(code: string, messageKey: string | null, field: string | null): UserField | null {
  const hint = `${field ?? ''} ${messageKey ?? ''}`.toLowerCase();
  if (code.startsWith('ECR-PWD') || hint.includes('password')) return 'password';
  if (hint.includes('email')) return 'email';
  if (hint.includes('sid')) return 'sid';
  if (hint.includes('username') || hint.includes('login')) return 'userName';

  return null;
}
