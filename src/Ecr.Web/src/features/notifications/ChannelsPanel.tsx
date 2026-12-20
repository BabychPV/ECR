import { useState, type JSX } from 'react';
import {
  Alert,
  Badge,
  Button,
  Group,
  ScrollArea,
  Select,
  Skeleton,
  Stack,
  Switch,
  Table,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, fieldProblem, FormModal } from '@/shared/ui/FormModal';
import { Hint } from '@/shared/ui/Hint';
import { Timestamp } from '@/shared/ui/Timestamp';
import { showApiError, showDone } from '@/shared/ui/notify';
import {
  createNotificationChannel,
  deleteNotificationChannel,
  listNotificationChannels,
  NotificationChannelsKey,
  replaceNotificationChannelSecret,
  testNotificationChannel,
  updateNotificationChannel,
  type NotificationChannel,
  type NotificationChannelSettings,
} from './api';
import { ChannelRolesField } from './ChannelRolesField';
import { showProbeResult } from './probeResult';
import { TransportSource } from './TransportSource';
import { usePendingLoading } from '@/features/common/usePendingLoading';

/**
 * Notification channels (`BE-33`, screen `/admin/notifications`).
 *
 * ⛔ The channel secret NEVER comes here — the server returns only `hasSecret`
 * (`NotificationChannelView`). That is why the secret field here is not "editing a
 * value" but a REPLACEMENT: show nothing, write a new one, or remove it.
 *
 * ⚠ A channel without a secret is shown with a warning, not a silent empty place:
 * such a channel exists, is enabled and will deliver NOTHING — and that is exactly the state
 * people find out about at the moment the notifications were needed.
 */
export function ChannelsPanel(): JSX.Element {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<ChannelDraft | null>(null);
  const [secretFor, setSecretFor] = useState<NotificationChannel | null>(null);
  const [secret, setSecret] = useState('');

  // ✎ C-05 (tester 06.12): a rejection about the entered value goes under the channel field, not a toast after Save.
  // `form` — a rejection without a known field: a line above the channel form, not under an arbitrary field.
  const [draftErrors, setDraftErrors] = useState<Partial<Record<ChannelField | 'form', string | undefined>>>({});
  const [secretError, setSecretError] = useState<string | null>(null);
  const editDraft = (next: ChannelDraft | null, field?: ChannelField): void => {
    setDraft(next);
    if (next === null) setDraftErrors({});
    else if (field !== undefined) setDraftErrors((current) => ({ ...current, [field]: undefined, form: undefined }));
  };

  // ⛔ R-06/X-01: a channel used to be deleted with a single click, without a question and without
  // feedback. A deleted channel means notifications that stop arriving, and
  // a person learns about it not from the screen but from the silence.
  const [removing, setRemoving] = useState<NotificationChannel | null>(null);
  // ⛔ U-3 (audit 2026-11): erasing the webhook address is irreversible (the server does not return it), so it goes through a confirmation with the name of the
  // channel, like channel deletion.
  const [clearingSecret, setClearingSecret] = useState(false);

  const channels = useQuery({
    queryKey: NotificationChannelsKey,
    queryFn: listNotificationChannels,
  });

  /*
   * ⛔ The key is `NotificationChannelsKey` from `api.ts`, SHARED with
   * `RulesMatrixPanel`: invalidating by this component's own key would
   * not touch the cache of the other consumer of the same data, and it would show stale data
   * until a random remount (this was a defect — see the comment next to the constant).
   */
  const invalidate = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: NotificationChannelsKey });
  };

  const save = useMutation({
    mutationFn: (value: ChannelDraft) =>
      value.id === null
        ? createNotificationChannel({
            name: value.name,
            kind: value.kind,
            settings: settingsOf(value),
          })
        : updateNotificationChannel(value.id, {
            name: value.name,
            isEnabled: value.isEnabled,
            settings: settingsOf(value),
          }),
    onSuccess: async () => {
      await invalidate();
      editDraft(null);
      showDone(t('notifications.channelSaved'));
    },
    onError: (error) => {
      const problem = fieldProblem(error);
      if (problem === null) showApiError(error);
      else setDraftErrors({ [channelFieldOf(problem.field, problem.messageKey) ?? 'form']: problem.message });
    },
  });

  // ⚠ `FR-14.26`: the spinner on the button appears only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(save.isPending);

  const remove = useMutation({
    mutationFn: (id: number) => deleteNotificationChannel(id),
    onSuccess: async () => {
      await invalidate();
      setRemoving(null);
      showDone(t('notifications.channelDeleted'));
    },
    onError: showApiError,
  });

  const removeLoading = usePendingLoading(remove.isPending);

  const saveSecret = useMutation({
    mutationFn: (value: { id: number; secret: string | null }) =>
      replaceNotificationChannelSecret(value.id, value.secret),
    onSuccess: async () => {
      await invalidate();
      setSecretFor(null);
      setSecret('');
      setClearingSecret(false);
      showDone(t('notifications.secretSaved'));
    },
    onError: (error) => {
      const problem = fieldProblem(error);
      if (problem === null) showApiError(error);
      else setSecretError(problem.message);
    },
  });

  const saveSecretLoading = usePendingLoading(saveSecret.isPending);

  const test = useMutation({
    mutationFn: (id: number) => testNotificationChannel(id),

    /*
     * ⛔ `ok: false` is the channel's ANSWER, not a request error (the server returns
     * `200` with the reason inside), so it is shown as an answer.
     * We take the reason from the catalog when the server named a `messageKey`, and as the server's raw
     * text when not: there can be no "failed" of our own here
     * (`ФВ-14.24`).
     */
    onSuccess: showProbeResult,
    onError: showApiError,
  });

  const testLoading = usePendingLoading(test.isPending);

  return (
    <Stack gap="sm">
      <Group justify="space-between" align="center">
        <Title order={2} size="h5">
          {t('notifications.channels')}
        </Title>

        <Button variant="default" onClick={() => editDraft(emptyDraft())}>
          {t('notifications.addChannel')}
        </Button>
      </Group>

      {/*
        ⛔ Directive D15 §0, rule L10: a failure of `GET …/channels` does NOT make
        the table empty. An empty channel list reads as "notifications are not
        configured", and the administrator creates a channel that already exists — and on the
        neighbouring tab the same failure also takes away the axis of the rules matrix.
      */}
      {channels.error !== null && (
        <ErrorAlert error={channels.error} onRetry={() => void channels.refetch()} />
      )}

      {channels.error === null && channels.isPending && (
        <Skeleton height={120} radius="sm" data-channels="pending" />
      )}

      {channels.error === null && !channels.isPending && channels.data.length === 0 && (
        <Stack gap="xs">
          <Text c="dimmed">{t('notifications.noChannels')}</Text>
          <Text size="sm" c="dimmed">
            {t('notifications.noChannelsHint')}
          </Text>
        </Stack>
      )}

      {channels.error === null && !channels.isPending && channels.data.length > 0 && (
        // ⛔ `X-19`: five columns + four action buttons made the row wider than the
        // page at 1280 px, and it scrolled HORIZONTALLY AS A WHOLE — together
        // with the heading and the "Add channel" button above the table. `KIT.md` §6.5:
        // the page does not scroll horizontally, wide content goes in its own
        // `overflow:auto` (the same technique as `SecurityPage`/`RoleMatrix`,
        // `PeriodsPage` — audit pass 5).
        <ScrollArea type="auto" offsetScrollbars>
          <Table striped highlightOnHover>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('notifications.channelName')}</Table.Th>
                <Table.Th>{t('notifications.channelKind')}</Table.Th>
                <Table.Th>{t('notifications.enabled')}</Table.Th>
                <Table.Th>{t('notifications.webhookUrl')}</Table.Th>
                <Table.Th>{t('notifications.modified')}</Table.Th>
                <Table.Th />
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {channels.data.map((channel) => (
                <Table.Tr key={channel.id}>
                  <Table.Td>{channel.name}</Table.Td>
                  <Table.Td>
                    <Stack gap="xs" align="flex-start">
                      <Text size="sm">{t(`notifications.kind.${channel.kind}`)}</Text>
                      <TransportSource channel={channel} />
                    </Stack>
                  </Table.Td>
                  <Table.Td>
                    {channel.isEnabled ? t('notifications.enabledYes') : t('notifications.enabledNo')}
                  </Table.Td>
                  <Table.Td>
                    {/*
                      ⛔ The channel secret is read by EXACTLY ONE sender — `TeamsWebhookSender`,
                      and for it this is the webhook address itself (without it it refuses:
                      "webhook address is not set"). `SmtpChannelSender` does not touch the
                      channel secret at all — the password is taken by the process transport.
                      So for email here it is not "no secret" (that would read as an
                      unfinished setup) but "not applicable".

                      ⚠ For Teams it is the opposite: a missing address is exactly the warning.
                      The channel is enabled and will deliver nothing, and people find out about it
                      when the notifications were needed.
                    */}
                    {channel.kind !== 'TeamsWebhook' ? (
                      <Hint label={t('notifications.secretNotUsedSmtp')} focusable>
                        <Text size="sm" c="dimmed">
                          {t('notifications.notApplicable')}
                        </Text>
                      </Hint>
                    ) : channel.hasSecret ? (
                      <Text size="sm">{t('notifications.webhookSet')}</Text>
                    ) : (
                      <Badge color="statusWarning" variant="light">
                        {t('notifications.webhookMissing')}
                      </Badge>
                    )}
                  </Table.Td>
                  <Table.Td>
                    <Timestamp value={channel.modifiedAt} />
                  </Table.Td>
                  <Table.Td>
                    <Group gap="xs" justify="flex-end">
                      {/* ⚠ `notifications.editChannel`, not the shared
                          `common.edit`: there is no such key in the catalog, and
                          adding a shared string for the sake of one screen would mean
                          deciding for all the others what this action is called there. */}
                      <Button size="xs" variant="subtle" onClick={() => editDraft(draftOf(channel))}>
                        {t('notifications.editChannel')}
                      </Button>
                      {/* ⚠ The action exists only where the secret is actually read: for email
                          the stored value goes nowhere, and the button would promise
                          a setting. */}
                      {channel.kind === 'TeamsWebhook' && (
                        <Button
                          size="xs"
                          variant="subtle"
                          onClick={() => {
                            setSecretFor(channel);
                            setSecret('');
                            setSecretError(null);
                          }}
                        >
                          {t('notifications.setWebhook')}
                        </Button>
                      )}
                      <Button
                        size="xs"
                        variant="subtle"
                        loading={testLoading && test.variables === channel.id}
                        onClick={() => {
                          if (test.isPending) return;
                          test.mutate(channel.id);
                        }}
                      >
                        {t('notifications.testChannel')}
                      </Button>
                      <Button
                        size="xs"
                        variant="subtle"
                        color="statusError"
                        loading={removeLoading && remove.variables === channel.id}
                        onClick={() => setRemoving(channel)}
                      >
                        {t('common.delete')}
                      </Button>
                    </Group>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </ScrollArea>
      )}

      <FormModal
        opened={draft !== null}
        onClose={() => editDraft(null)}
        title={t('notifications.channelForm')}
      >
        {draft !== null && (
          <Stack gap="sm">
            {draftErrors.form !== undefined && (
              <Alert color="statusError" data-testid="form-error">
                {draftErrors.form}
              </Alert>
            )}
            <TextInput
              label={t('notifications.channelName')}
              value={draft.name}
              error={draftErrors.name}
              data-autofocus
              onChange={(event) => editDraft({ ...draft, name: event.currentTarget.value }, 'name')}
            />

            {/* ⚠ The transport is set only on creation: the server does not change it
                (`UpdateNotificationChannelRequest` has no such field), and
                the displayed choice would promise something that will not happen. */}
            <Select
              label={t('notifications.channelKind')}
              data={[
                { value: 'Smtp', label: t('notifications.kind.Smtp') },
                { value: 'TeamsWebhook', label: t('notifications.kind.TeamsWebhook') },
              ]}
              value={draft.kind}
              disabled={draft.id !== null}
              allowDeselect={false}
              onChange={(value) => {
                if (value !== null) editDraft({ ...draft, kind: value as ChannelDraft['kind'] });
              }}
            />

            {draft.id !== null && (
              <Switch
                label={t('notifications.enabled')}
                checked={draft.isEnabled}
                onChange={(event) => editDraft({ ...draft, isEnabled: event.currentTarget.checked })}
              />
            )}

            {/*
              ⛔ The form shows EXACTLY the fields the server actually reads, and this
              was verified in the sender code, not by names in the contract:
              `SmtpChannelSender` takes `settings.Recipients` and
              `settings.Title` (subject prefix) from the channel, while the transport — server, sender
              and password — comes from the PROCESS configuration (`Smtp:Host`, `Smtp:From`).
              The fields `host`/`port`/`from`/`useTls` are neither here nor in the
              response contract, and in the request they give `422` (`c3652cee`).

              ⚠ Where the transport comes from is told by the server (`transportFromConfiguration`)
              when the channel already exists. For a new channel there is no response yet, so a
              static hint stays there: inventing the flag in advance would mean
              speaking for the server.
            */}
            {draft.kind === 'Smtp' && (
              <>
                {draft.transportFromConfiguration === null || draft.transportConfigured === null ? (
                  <Text size="sm" c="dimmed">
                    {t('notifications.smtpTransportHint')}
                  </Text>
                ) : (
                  <TransportSource
                    channel={{
                      kind: draft.kind,
                      transportFromConfiguration: draft.transportFromConfiguration,
                      transportConfigured: draft.transportConfigured,
                    }}
                  />
                )}

                <TextInput
                  label={t('notifications.smtpRecipients')}
                  description={t('notifications.smtpRecipientsHint')}
                  value={draft.recipients}
                  error={draftErrors.recipients}
                  onChange={(event) => editDraft({ ...draft, recipients: event.currentTarget.value }, 'recipients')}
                />

                <ChannelRolesField
                  value={draft.recipientRoleIds}
                  onChange={(ids) => editDraft({ ...draft, recipientRoleIds: ids }, 'recipients')}
                />
              </>
            )}

            {/* ⚠ There is one field (`settings.title`), which means it differs: in an email it is
                the subject PREFIX (`SmtpChannelSender.SubjectOf`), in Teams —
                the card title (`TeamsWebhookSender.TitleOf`). So the label and
                the hint depend on the transport. */}
            <TextInput
              label={
                draft.kind === 'Smtp'
                  ? t('notifications.subjectPrefix')
                  : t('notifications.teamsTitle')
              }
              description={
                draft.kind === 'Smtp'
                  ? t('notifications.subjectPrefixHint')
                  : t('notifications.teamsTitleHint')
              }
              value={draft.title}
              error={draftErrors.title}
              onChange={(event) => editDraft({ ...draft, title: event.currentTarget.value }, 'title')}
            />

            <DialogFooter>
              <Button variant="default" onClick={() => editDraft(null)}>
                {t('common.cancel')}
              </Button>
              <Button
                data-dialog-primary
                loading={saveLoading}
                disabled={draft.name.trim().length === 0}
                onClick={() => {
                  if (save.isPending) return;
                  save.mutate(draft);
                }}
              >
                {t('common.save')}
              </Button>
            </DialogFooter>
          </Stack>
        )}
      </FormModal>

      <FormModal
        opened={secretFor !== null}
        onClose={() => setSecretFor(null)}
        title={t('notifications.setWebhook')}
      >
        {secretFor !== null && (
          <Stack gap="sm">
            {/* ⛔ The current value is not shown here and there is nothing to show it with: the server
                does not return the address (only the `hasSecret` flag). So the label
                speaks of REPLACEMENT, not editing.

                ⚠ The server's limit is also named: the webhook host is checked against a list of
                allowed suffixes, and a disallowed one gives `422 ECR-REQ-0422` —
                learning about this from a silent refusal would cost more. */}
            <Text size="sm" c="dimmed">
              {t('notifications.webhookHint')}
            </Text>

            <TextInput
              label={t('notifications.webhookUrl')}
              type="password"
              value={secret}
              error={secretError}
              data-autofocus
              onChange={(event) => {
                setSecret(event.currentTarget.value);
                setSecretError(null);
              }}
            />

            <DialogFooter>
              <Button
                variant="outline"
                color="statusError"
                disabled={!secretFor.hasSecret}
                onClick={() => setClearingSecret(true)}
              >
                {t('notifications.clearWebhook')}
              </Button>
              <Button
                data-dialog-primary
                loading={saveSecretLoading}
                disabled={secret.trim().length === 0}
                onClick={() => {
                  if (saveSecret.isPending) return;
                  saveSecret.mutate({ id: secretFor.id, secret });
                }}
              >
                {t('common.save')}
              </Button>
            </DialogFooter>
          </Stack>
        )}
      </FormModal>

      <ConfirmModal
        opened={clearingSecret && secretFor !== null}
        title={t('notifications.clearWebhookTitle', { name: secretFor?.name ?? '' })}
        text={t('notifications.clearWebhookText')}
        verb={t('notifications.clearWebhook')}
        isPending={saveSecret.isPending}
        onConfirm={() => {
          if (secretFor !== null && !saveSecret.isPending) saveSecret.mutate({ id: secretFor.id, secret: null });
        }}
        onClose={() => setClearingSecret(false)}
      />

      <ConfirmModal
        opened={removing !== null}
        title={t('notifications.deleteChannelTitle', { name: removing?.name ?? '' })}
        text={t('notifications.deleteChannelText')}
        verb={t('common.delete')}
        isPending={remove.isPending}
        onConfirm={() => {
          if (removing !== null) remove.mutate(removing.id);
        }}
        onClose={() => setRemoving(null)}
      />
    </Stack>
  );
}

/**
 * Channel draft in the form: strings, because the form works with text, not with `null`.
 *
 * ⚠ The fields `host`/`port`/`from`/`useTls` are deliberately ABSENT here: the server rejects
 * them with `422 ECR-REQ-0422` (`notificationChannelTransportFromConfiguration`).
 *
 * ⚠ `transportFromConfiguration` and `transportConfigured` are flags from the server's
 * RESPONSE, they do not go to the server; `null` — the channel is not yet created, and the server
 * has said nothing about it.
 */
interface ChannelDraft {
  readonly id: number | null;
  readonly name: string;
  readonly kind: 'Smtp' | 'TeamsWebhook';
  readonly isEnabled: boolean;
  readonly recipients: string;
  readonly recipientRoleIds: readonly number[];
  readonly title: string;
  readonly transportFromConfiguration: boolean | null;
  readonly transportConfigured: boolean | null;
}

function emptyDraft(): ChannelDraft {
  return {
    id: null,
    name: '',
    kind: 'Smtp',
    isEnabled: true,
    recipients: '',
    recipientRoleIds: [],
    title: '',
    transportFromConfiguration: null,
    transportConfigured: null,
  };
}

function draftOf(channel: NotificationChannel): ChannelDraft {
  return {
    id: channel.id,
    name: channel.name,
    kind: channel.kind,
    isEnabled: channel.isEnabled,
    recipients: (channel.settings.recipients ?? []).join(', '),
    recipientRoleIds: channel.settings.recipientRoleIds ?? [],
    title: channel.settings.title ?? '',
    transportFromConfiguration: channel.transportFromConfiguration,
    transportConfigured: channel.transportConfigured,
  };
}

/**
 * Draft → non-secret parameters.
 *
 * ⚠ An empty string goes as `null`, not as `''`: `''` in settings would mean
 * "set to empty", and the server would store exactly that.
 *
 * ⛔ The return type is `NotificationChannelSettings` (response: only `recipients`
 * and `title`), not the wider `NotificationChannelSettingsInput`: so `host`,
 * added here, will not compile instead of going to the server and getting `422`.
 */
function settingsOf(draft: ChannelDraft): NotificationChannelSettings {
  if (draft.kind === 'Smtp') {
    return {
      recipients: draft.recipients
        .split(',')
        .map((one) => one.trim())
        .filter((one) => one.length > 0),
      // ⚠ Roles ALWAYS go: PUT replaces them entirely, so without this field every channel save would erase them.
      recipientRoleIds: [...draft.recipientRoleIds],
      title: blankToNull(draft.title),
    };
  }

  return { title: blankToNull(draft.title) };
}

function blankToNull(value: string): string | null {
  return value.trim().length === 0 ? null : value.trim();
}

type ChannelField = 'name' | 'recipients' | 'title';

/** Which channel field a server refusal lands under (field or refusal key); `null` — the field is unknown (the line above the form). */
function channelFieldOf(field: string | null, messageKey: string | null): ChannelField | null {
  const hint = `${field ?? ''} ${messageKey ?? ''}`.toLowerCase();
  if (hint.includes('recipient') || hint.includes('role')) return 'recipients';
  if (hint.includes('title') || hint.includes('subject')) return 'title';
  if (hint.includes('name')) return 'name';

  return null;
}
