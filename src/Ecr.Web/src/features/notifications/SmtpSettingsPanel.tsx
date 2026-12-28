import { useEffect, useRef, useState, type JSX } from 'react';
import {
  Alert,
  Badge,
  Button,
  Checkbox,
  Group,
  NumberInput,
  PasswordInput,
  Select,
  Skeleton,
  Stack,
  Switch,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { keptRead } from '@/shared/ui/keptRead';
import { showApiError, showDone } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import {
  getSmtpSettings,
  saveSmtpSettings,
  SmtpSettingsKey,
  testSmtpSettings,
  type SmtpSettings,
  type SmtpSettingsInput,
} from './api';
import { showProbeResult } from './probeResult';

/** Refusal key `422`: the address was changed and the stored password is not confirmed (`SaveSmtpSettingsHandler`). */
const SmtpPasswordReentryRequiredKey = 'err.ECR-REQ-0422.smtpPasswordReentryRequired';

/** Stable `id` of the password field: Mantine builds `-description` and `-error` from it. */
const SmtpPasswordId = 'smtp-password';

/**
 * SMTP settings that the administrator sets in the system (`D-263`, `GET/PUT /notifications/smtp`).
 *
 * ⛔ The password is WRITE-ONLY: the server returns `hasPassword`, not the value, so the field is always empty, and
 * empty means "do not change". Only what the person entered this time is sent.
 *
 * ⚠ "Send test" sends an email via the EFFECTIVE settings (stored, otherwise the process configuration)
 * — so new values must be saved before being checked. A transport refusal is shown as a category
 * from the catalog (`notifications.test.smtp.*`), not as the server's raw text, when the category is known.
 */
export function SmtpSettingsPanel(): JSX.Element {
  const queryClient = useQueryClient();
  const settings = useQuery({
    queryKey: SmtpSettingsKey,
    queryFn: getSmtpSettings,
  });
  const [draft, setDraft] = useState<SmtpDraft | null>(null);
  const [testTo, setTestTo] = useState('');
  const [passwordHint, setPasswordHint] = useState<string | null>(null);
  const passwordRef = useRef<HTMLInputElement>(null);

  /*
   * ⛔ L9-33: an unsaved draft is protected the same way as the rules matrix and templates: navigating
   * by route asks `UnsavedGuard` (the source exists only while there is a draft; there is no `flush` — a silent
   * `PUT` of the mail settings on navigation is unacceptable), closing the tab — the browser's standard question.
   * Before that, leaving the page silently lost the entered host, address and password.
   */
  const dirty = draft !== null;
  useEffect(() => {
    if (!dirty) return undefined;

    return registerUnsavedSource('smtp-settings', {
      hasUnsaved: () => true,
      unsavedCount: () => 1,
    });
  }, [dirty]);
  useEffect(() => {
    if (!dirty) return undefined;

    const warn = (event: BeforeUnloadEvent): void => {
      event.preventDefault();
      // Old browsers show the question only for a non-empty `returnValue`.
      event.returnValue = '';
    };
    window.addEventListener('beforeunload', warn);

    return () => window.removeEventListener('beforeunload', warn);
  }, [dirty]);

  // ⚠ The refusal "enter the password again" — focus goes to the password field: the toast disappears, and a screen reader
  // otherwise does not know WHERE to fix it (the field already has `aria-invalid` and the error description).
  useEffect(() => {
    if (passwordHint !== null) passwordRef.current?.focus();
  }, [passwordHint]);

  const save = useMutation({
    mutationFn: (value: SmtpDraft) => saveSmtpSettings(inputOf(value)),
    onMutate: () => setPasswordHint(null),
    onSuccess: async (saved) => {
      queryClient.setQueryData(SmtpSettingsKey, saved);
      setDraft(null);
      showDone(t('smtp.saved'));
    },
    onError: (error) => {
      // ⛔ S1 (ent6): the address was changed, and the stored password is not carried over — highlight the password field.
      if (
        error instanceof EcrApiError &&
        error.problem.status === 422 &&
        error.problem.extensions2?.['messageKey'] === SmtpPasswordReentryRequiredKey
      ) {
        setPasswordHint(t('err.ECR-REQ-0422.smtpPasswordReentryRequired'));
      }
      showApiError(error);
    },
  });

  const test = useMutation({
    mutationFn: (to: string) => testSmtpSettings(to),
    onSuccess: showProbeResult,
    onError: showApiError,
  });

  const saveLoading = usePendingLoading(save.isPending);
  const testLoading = usePendingLoading(test.isPending);

  const title = (
    <Title order={2} size="h5">
      {t('smtp.title')}
    </Title>
  );

  const { lost, notice } = keptRead(settings);
  if (lost !== null) {
    return (
      <Stack gap="sm">
        {title}
        {lost}
      </Stack>
    );
  }

  if (settings.data === undefined) {
    return (
      <Stack gap="sm">
        {title}
        <Skeleton height={160} radius="sm" data-smtp="pending" />
      </Stack>
    );
  }

  const form = draft ?? draftOf(settings.data);
  const set = (patch: Partial<SmtpDraft>): void => setDraft({ ...form, ...patch });
  // ⛔ ent6 S1: the server rejects a password without encryption (`smtpPasswordNeedsTls`) — we say so next to the
  // encryption field BEFORE saving, not only with a toast after the refusal.
  const passwordNeedsTls = form.authMode === 'Password' && form.encryptionMode === 'None';
  // ⛔ L9-28: while `PUT` runs the form is locked. `onSuccess` clears the draft entirely (`setDraft(null)`), so
  // an edit between the "Save" click and the response would silently vanish: it was not in the request body.
  const locked = save.isPending;
  const portOk = portValid(form.port);

  return (
    <Stack gap="sm">
      {title}
      {notice}
      <Text size="sm" c="dimmed">
        {t('smtp.hint')}
      </Text>
      <Group gap="xs">
        <Badge
          color={settings.data.configured ? 'statusSuccess' : 'statusWarning'}
          variant="light"
          data-smtp-source={settings.data.source}
        >
          {sourceLabel(settings.data.source)}
        </Badge>
      </Group>
      {/* ✎ project-window stage 6: mail is not configured — emails are not lost but wait in the queue; we say how many. */}
      {!settings.data.configured && (settings.data.queuedMails ?? 0) > 0 ? (
        <Alert color="statusWarning" variant="light" data-smtp-queued={settings.data.queuedMails ?? 0}>
          {t('smtp.queuedWaiting', { count: settings.data.queuedMails ?? 0 })}
        </Alert>
      ) : null}

      <Group grow align="flex-start">
        <TextInput label={t('smtp.host')} readOnly={locked} value={form.host} onChange={(e) => set({ host: e.currentTarget.value })} />
        <NumberInput
          label={t('smtp.port')}
          value={form.port}
          readOnly={locked}
          min={1}
          max={65535}
          allowDecimal={false}
          allowNegative={false}
          error={portOk ? undefined : t('err.ECR-REQ-0422.smtpSettingsInvalid', { name: t('smtp.port') })}
          // ⛔ L9-32: the field value is as the person entered it. Before that an empty field instantly became `587` (erasing and
          // typing another port was impossible — digits were appended to 587), and `70000` until blur
          // (Mantine clamps only on blur) went to the server and came back as a generic refusal.
          onChange={(value) => set({ port: value })}
        />
        <Select
          label={t('smtp.encryption')}
          allowDeselect={false}
          data={[
            { value: 'StartTls', label: t('smtp.encryption.StartTls') },
            { value: 'None', label: t('smtp.encryption.None') },
          ]}
          value={form.encryptionMode}
          disabled={locked}
          error={passwordNeedsTls ? t('err.ECR-REQ-0422.smtpPasswordNeedsTls') : null}
          onChange={(value) => {
            if (value !== null) set({ encryptionMode: value as SmtpDraft['encryptionMode'] });
          }}
        />
      </Group>

      <Group grow align="flex-start">
        <TextInput
          label={t('smtp.from')}
          value={form.fromAddress}
          readOnly={locked}
          onChange={(e) => set({ fromAddress: e.currentTarget.value })}
        />
        <TextInput
          label={t('smtp.fromName')}
          value={form.fromName}
          readOnly={locked}
          onChange={(e) => set({ fromName: e.currentTarget.value })}
        />
      </Group>

      <Select
        label={t('smtp.auth')}
        allowDeselect={false}
        data={[
          { value: 'None', label: t('smtp.auth.None') },
          { value: 'Password', label: t('smtp.auth.Password') },
        ]}
        value={form.authMode}
        disabled={locked}
        onChange={(value) => {
          if (value !== null) set({ authMode: value as SmtpDraft['authMode'] });
        }}
      />

      {form.authMode === 'Password' && (
        <Group grow align="flex-start">
          <TextInput
            label={t('smtp.user')}
            value={form.userName}
            readOnly={locked}
            onChange={(e) => set({ userName: e.currentTarget.value })}
          />
          <PasswordInput
            label={t('smtp.password')}
            description={settings.data.hasPassword ? t('smtp.passwordStored') : t('smtp.passwordNone')}
            autoComplete="new-password"
            ref={passwordRef}
            id={SmtpPasswordId}
            error={passwordHint}
            // ⚠ Mantine’s `PasswordInput` sets neither `aria-invalid` nor a reference to the
            // description and error on the inner field (`TextInput` does) — a screen reader would hear neither "saved" nor the refusal.
            aria-invalid={passwordHint !== null}
            aria-describedby={
              passwordHint === null ? `${SmtpPasswordId}-description` : `${SmtpPasswordId}-description ${SmtpPasswordId}-error`
            }
            value={form.password}
            readOnly={locked}
            onChange={(e) => {
              setPasswordHint(null);
              set({ password: e.currentTarget.value });
            }}
          />
        </Group>
      )}

      {form.authMode === 'Password' && settings.data.hasPassword && (
        <Checkbox
          label={t('smtp.clearPassword')}
          checked={form.clearPassword}
          disabled={locked}
          onChange={(e) => set({ clearPassword: e.currentTarget.checked })}
        />
      )}

      <Switch
        label={t('smtp.enabled')}
        checked={form.isEnabled}
        disabled={locked}
        onChange={(e) => set({ isEnabled: e.currentTarget.checked })}
      />

      <Group justify="flex-end">
        <Button
          loading={saveLoading}
          // F322: the server keeps no version of it, so what is shown could be written over a newer edit unseen.
          disabled={draft === null || !portOk || notice !== null}
          onClick={() => {
            // ⚠ Until the `usePendingLoading` threshold the button is still active: a second click does not send a second PUT.
            if (save.isPending) return;
            save.mutate(form);
          }}
        >
          {t('smtp.save')}
        </Button>
      </Group>

      <Group align="flex-end">
        <TextInput
          label={t('smtp.testTo')}
          value={testTo}
          onChange={(e) => setTestTo(e.currentTarget.value)}
          style={{ flex: 1 }}
        />
        <Button
          variant="default"
          loading={testLoading}
          disabled={testTo.trim().length === 0 || draft !== null}
          onClick={() => {
            // ⚠ A second probe on top of the first is a second email and an extra step of the probe quota (`SmtpTestRateLimitPolicy`;
            // `D-263` says nothing about the quota — only that SMTP is configured in the system).
            if (test.isPending) return;
            test.mutate(testTo.trim());
          }}
        >
          {t('smtp.testSend')}
        </Button>
      </Group>
    </Stack>
  );
}

/** Label of the transport source; literals, not a template key — the key guard sees every string. */
function sourceLabel(source: string): string {
  if (source === 'database') return t('smtp.source.database');
  if (source === 'configuration') return t('smtp.source.configuration');

  return t('smtp.source.none');
}

/** Form draft: strings and booleans; `password` — only what was entered THIS time. */
interface SmtpDraft {
  readonly host: string;
  /** As in the field: a number, or a string (empty or incomplete input) — then saving is not possible. */
  readonly port: number | string;
  readonly encryptionMode: 'None' | 'StartTls';
  readonly fromAddress: string;
  readonly fromName: string;
  readonly authMode: 'None' | 'Password';
  readonly userName: string;
  readonly password: string;
  readonly clearPassword: boolean;
  readonly isEnabled: boolean;
}

function draftOf(value: SmtpSettings): SmtpDraft {
  return {
    host: value.host,
    port: value.port,
    encryptionMode: value.encryptionMode,
    fromAddress: value.fromAddress,
    fromName: value.fromName ?? '',
    authMode: value.authMode,
    userName: value.userName ?? '',
    password: '',
    clearPassword: false,
    isEnabled: value.isEnabled,
  };
}

/** The port the server will accept per the form (`SaveSmtpSettingsHandler.Validate`): an integer 1–65535. */
export function portValid(port: number | string): boolean {
  return typeof port === 'number' && Number.isInteger(port) && port >= 1 && port <= 65535;
}

/** Empty strings go as `null`; an empty password — "do not change". */
function inputOf(draft: SmtpDraft): SmtpSettingsInput {
  const blank = (v: string): string | null => (v.trim().length === 0 ? null : v.trim());

  return {
    host: blank(draft.host),
    port: Number(draft.port),
    encryptionMode: draft.encryptionMode,
    fromAddress: blank(draft.fromAddress),
    fromName: blank(draft.fromName),
    authMode: draft.authMode,
    userName: blank(draft.userName),
    password: draft.password.length === 0 ? null : draft.password,
    clearPassword: draft.clearPassword,
    isEnabled: draft.isEnabled,
  };
}
