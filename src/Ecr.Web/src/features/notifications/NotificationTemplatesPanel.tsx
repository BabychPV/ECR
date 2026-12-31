import { useEffect, useState, type JSX } from 'react';
import { Button, Group, List, Select, Skeleton, Stack, Text, Textarea, TextInput, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { RoleView } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import {
  getNotificationRules,
  listNotificationChannels,
  listUiStringsRaw,
  NotificationChannelsKey,
  NotificationRulesKey,
  notificationTemplateStringsKey,
  setNotificationTemplateString,
  type NotificationChannel,
  type NotificationRuleMatrix,
  type UiStringRawRow,
} from '@/features/notifications/api';
import {
  TemplatedEvents,
  templateProblem,
  type TemplatedEvent,
  type TemplateProblem,
} from '@/features/notifications/notificationTemplates';
import { DefaultLanguage, t } from '@/shared/i18n';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { can, useSession } from '@/shared/session/useSession';
import { keptRead } from '@/shared/ui/keptRead';
import { showApiError, showDone } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';

/** Permission of the string catalog editor: email templates are catalog strings. */
const ManageLocalization = 'System.ManageLocalization';

/** Draft of a template for one language. */
interface TemplateDraft {
  readonly subject: string;
  readonly body: string;
}

/**
 * Message templates (`CL-6`, `D-263`, `FR-12.4a`): "on which event WHAT to send and TO WHOM".
 *
 * ⚠ L9-34: here and below `D-256` used to stand - that is the renaming of AF methodologies. Notification settings in
 * the system are `D-263`; "D256" lives only in the migration name `D256SmtpSettingsAndChannelRoles` (historically,
 * a note in `D-263` itself).
 *
 * ⛔ There is no separate template store and none is invented: the email subject and body are catalog strings
 * (`notifications.periodOpened.subject` …), which the server takes by key and fills in
 * `{project}`/`{period}` in each recipient's language (`PeriodStateJob.NotifyAsync`, `NotificationText`).
 * So reading is a raw list of the language (`GET /ui-strings?lang=`, without English substitution), and writing is
 * `PUT /ui-strings/{lang}/{key}`, the same as in the string editor.
 *
 * ⚠ "Who will receive it" is derived from the matrix of rules and channels, not a separate setting: channel recipients are
 * roles (`D-263`, no named persons), and the rule decides whether the event goes through this channel. Period events have
 * severity `Info`, so a rule with a higher threshold does NOT let them through - and this is stated in words.
 *
 * ⛔ The order of states - refusal → waiting → empty → data (directive No. 15, `L10`).
 */
export function NotificationTemplatesPanel(): JSX.Element {
  const session = useSession();
  const allowed = can(session.data, ManageLocalization);

  const title = (
    <Title order={2} size="h5">
      {t('notificationTemplates.title')}
    </Title>
  );

  return (
    <Stack gap="sm">
      {title}
      <Text size="sm" c="dimmed">
        {t('notificationTemplates.hint')}
      </Text>
      {allowed ? (
        <TemplatesEditor />
      ) : (
        <Text size="sm" data-notification-templates="forbidden">
          {t('notificationTemplates.noPermission')}
        </Text>
      )}
    </Stack>
  );
}

function TemplatesEditor(): JSX.Element {
  const queryClient = useQueryClient();
  const languages = useLanguages();

  const [eventKind, setEventKind] = useState<TemplatedEvent['eventKind']>(TemplatedEvents[0].eventKind);
  const [lang, setLang] = useState(DefaultLanguage);
  const [draft, setDraft] = useState<TemplateDraft | null>(null);

  const strings = useQuery({
    queryKey: notificationTemplateStringsKey(lang),
    queryFn: () => listUiStringsRaw(lang),
  });

  const template: TemplatedEvent = TemplatedEvents.find((item) => item.eventKind === eventKind) ?? TemplatedEvents[0];
  const isDefault = lang === DefaultLanguage || languages.data?.find((l) => l.code === lang)?.isDefault === true;

  const dirty = draft !== null;

  useEffect(() => {
    if (!dirty) return undefined;

    return registerUnsavedSource('notification-templates', {
      hasUnsaved: () => true,
      unsavedCount: () => 1,
    });
  }, [dirty]);

    // ⛔ L9-33: closing or reloading the tab is not blocked by the router - the browser's standard prompt,
    // only while there is a draft (like `RulesMatrixPanel`).
  useEffect(() => {
    if (!dirty) return undefined;

    const warn = (event: BeforeUnloadEvent): void => {
      event.preventDefault();
      event.returnValue = '';
    };
    window.addEventListener('beforeunload', warn);

    return () => window.removeEventListener('beforeunload', warn);
  }, [dirty]);

  const save = useMutation({
    mutationFn: async (next: { subject: string | undefined; body: string | undefined }) => {
            // ⚠ Sequentially, not in parallel: two edits of one catalog are two `Revision` versions; the order
            // is not important, but the second refusal (`422`) must arrive AFTER the first success, so the screen does not
            // show "saved" for half of it.
      if (next.subject !== undefined) await setNotificationTemplateString(lang, template.subjectKey, next.subject);
      if (next.body !== undefined) await setNotificationTemplateString(lang, template.bodyKey, next.body);
    },
    onSuccess: async () => {
      setDraft(null);
      await queryClient.invalidateQueries({ queryKey: ['ui-strings'] });
      showDone(t('notificationTemplates.saved'));
    },
    onError: async (error: unknown) => {
            // The first half may already have been written - re-read so the screen does not lie about the database.
      await queryClient.invalidateQueries({
        queryKey: notificationTemplateStringsKey(lang),
      });
      showApiError(error);
    },
  });
  const saveLoading = usePendingLoading(save.isPending);

  const { lost, notice } = keptRead(languages, strings);
  if (lost !== null) return lost;

  if (languages.data === undefined || strings.data === undefined) {
    return (
      <Stack gap="xs" aria-busy="true" data-notification-templates="pending">
        <Skeleton height={28} />
        <Skeleton height={28} />
        <Skeleton height={80} />
      </Stack>
    );
  }

  if (languages.data.length === 0) {
    return (
      <Text size="sm" data-notification-templates="no-languages">
        {t('notificationTemplates.noLanguages')}
      </Text>
    );
  }

  const subjectRow = strings.data.items.find((row) => row.key === template.subjectKey);
  const bodyRow = strings.data.items.find((row) => row.key === template.bodyKey);

  const selectors = (
    <Group align="flex-end" gap="sm">
      <Select
        label={t('notificationTemplates.event')}
        allowDeselect={false}
        disabled={dirty}
        data={TemplatedEvents.map((item) => ({
          value: item.eventKind,
          label: eventLabel(item.eventKind),
        }))}
        value={eventKind}
        onChange={(value) => {
          if (value !== null) setEventKind(value as TemplatedEvent['eventKind']);
        }}
      />
      <Select
        label={t('notificationTemplates.language')}
        allowDeselect={false}
        disabled={dirty}
        data={languages.data.map((language) => ({
          value: language.code,
          label: language.nameNative,
        }))}
        value={lang}
        onChange={(value) => {
          if (value !== null) setLang(value);
        }}
      />
    </Group>
  );

    // ⚠ The key is not in the catalog - the server is newer/older than the seed. An empty form here would write a row
    // the server does not read, so there is no form, and the reason is named.
  if (subjectRow === undefined || bodyRow === undefined) {
    return (
      <Stack gap="sm">
        {selectors}
        <Text size="sm" data-notification-templates="not-in-catalog">
          {t('notificationTemplates.notInCatalog')}
        </Text>
      </Stack>
    );
  }

  const stored: TemplateDraft = {
    subject: valueOf(subjectRow, isDefault),
    body: valueOf(bodyRow, isDefault),
  };
  const form = draft ?? stored;
  const subjectProblem = templateProblem(form.subject, subjectRow.reference, isDefault, template.placeholders);
  const bodyProblem = templateProblem(form.body, bodyRow.reference, isDefault, template.placeholders);
  const untranslated = !isDefault && (subjectRow.value === null || bodyRow.value === null);
    // ⛔ L9-28: fields are locked during the write (`readOnly={save.isPending}` below) - `onSuccess` drops
    // the whole draft (`setDraft(null)`), and an edit made during `PUT` would silently vanish.
  const placeholders = template.placeholders.map((name) => `{${name}}`).join(', ');

  return (
    <Stack gap="sm">
      {notice}
      {selectors}

      <Recipients eventKind={eventKind} addressed={template.addressed} />

      {untranslated && (
        <Text size="sm" c="dimmed" data-notification-templates="untranslated">
          {t('notificationTemplates.untranslated')}
        </Text>
      )}

      <TextInput
        label={t('notificationTemplates.subject')}
        description={
          isDefault
            ? undefined
            : t('notificationTemplates.reference', {
                text: subjectRow.reference,
              })
        }
        value={form.subject}
        readOnly={save.isPending}
        error={problemText(subjectProblem, template.subjectKey, template.placeholders)}
        onChange={(event) => setDraft({ ...form, subject: event.currentTarget.value })}
      />
      <Textarea
        label={t('notificationTemplates.body')}
        description={isDefault ? undefined : t('notificationTemplates.reference', { text: bodyRow.reference })}
        autosize
        minRows={3}
        value={form.body}
        readOnly={save.isPending}
        error={problemText(bodyProblem, template.bodyKey, template.placeholders)}
        onChange={(event) => setDraft({ ...form, body: event.currentTarget.value })}
      />
      <Text size="xs" c="dimmed">
        {t('notificationTemplates.placeholders', { names: placeholders })}
      </Text>

      <Group gap="xs">
        <Button
          loading={saveLoading}
          // F322: the server keeps no version of it, so what is shown could be written over a newer edit unseen.
          disabled={notice !== null || !dirty || subjectProblem !== null || bodyProblem !== null}
          onClick={() => {
            if (save.isPending) return;
            save.mutate({
              subject: form.subject === stored.subject ? undefined : form.subject,
              body: form.body === stored.body ? undefined : form.body,
            });
          }}
        >
          {t('notificationTemplates.save')}
        </Button>
        <Button variant="default" disabled={!dirty || save.isPending} onClick={() => setDraft(null)}>
          {t('common.cancel')}
        </Button>
        {dirty && (
          <Text size="xs" c="dimmed" fs="italic" data-testid="notification-templates-unsaved">
            {t('notificationTemplates.unsaved')}
          </Text>
        )}
      </Group>
    </Stack>
  );
}

/**
 * Who will receive this event's email: enabled matrix rules × channels × channel recipient roles.
 *
 * ⚠ A refusal here does not crash the editor: the template text is edited without the matrix too, and "unknown to whom" is
 * stated in words with a retry, not an empty list (empty ≠ unknown).
 *
 * ✎ D-451: the sheet email is addressed. To whom - the event text says (approvers of the current step / owner and
 * participants), while the rule's channel only enables mail: its addresses and roles are not taken, the Teams channel does not send.
 */
function Recipients({
  eventKind,
  addressed,
}: {
  readonly eventKind: TemplatedEvent['eventKind'];
  readonly addressed?: TemplatedEvent['addressed'];
}): JSX.Element {
  const session = useSession();
  const rules = useQuery<NotificationRuleMatrix>({
    queryKey: NotificationRulesKey,
    queryFn: getNotificationRules,
  });
  const channels = useQuery<NotificationChannel[]>({
    queryKey: NotificationChannelsKey,
    queryFn: listNotificationChannels,
  });
  const canListRoles = can(session.data, 'Security.ManageRoles');
  const roles = useQuery({
    queryKey: ['roles'],
    queryFn: () => apiFetch<RoleView[]>('/api/v1/roles'),
    enabled: canListRoles,
  });

  const heading = (
    <Text size="sm" fw={600}>
      {t('notificationTemplates.recipients')}
    </Text>
  );

  const { lost, notice } = keptRead(rules, channels);
  if (lost !== null) {
    return (
      <Stack gap="xs" data-notification-recipients="error">
        {heading}
        {lost}
      </Stack>
    );
  }

  if (rules.data === undefined || channels.data === undefined) {
    return (
      <Stack gap="xs" aria-busy="true" data-notification-recipients="pending">
        {heading}
        <Skeleton height={20} />
      </Stack>
    );
  }

    // ⛔ L9-29: a disabled channel is not a recipient. The dispatch takes only enabled channels
    // (`INotificationDispatchStore.cs`, `TargetsOf`: `Channels.Where(c => c.IsEnabled && …)`), so
    // a rule on a disabled channel produces no email - showing it in "who will receive" would mean promising
    // an email that will not come.
  const byId = new Map(
    channels.data.filter((channel) => channel.isEnabled).map((channel) => [channel.id, channel]),
  );
  const roleCode = new Map((roles.data ?? []).map((role) => [role.id, role.code]));
  const enabled = rules.data.rules.filter(
    (rule) => rule.eventKind === eventKind && rule.isEnabled && byId.has(rule.channelId),
  );

  if (enabled.length === 0) {
    return (
      <Stack gap="xs" data-notification-recipients="none">
        {heading}
        {notice}
        <Text size="sm">{t('notificationTemplates.recipientsNone')}</Text>
      </Stack>
    );
  }

  if (addressed !== undefined) {
    return (
      <Stack gap="xs" data-notification-recipients="addressed">
        {heading}
        {notice}
        <Text size="sm">
          {addressed === 'sheetSubmitted'
            ? t('notificationTemplates.recipientsSheetSubmitted')
            : addressed === 'sheetApproved'
              ? t('notificationTemplates.recipientsSheetApproved')
              : addressed === 'ownerStandInChanged'
                ? t('notificationTemplates.recipientsOwnerStandInChanged')
                : t('notificationTemplates.recipientsSheetReturned')}
        </Text>
        <List size="sm" spacing="xs">
          {enabled.map((rule) => {
            const channel = byId.get(rule.channelId) as NotificationChannel;
            const notes: string[] = [];

            if (channel.kind !== 'Smtp') notes.push(t('notificationTemplates.recipientsTeamsIgnored'));
            else notes.push(t('notificationTemplates.recipientsTransportOnly'));
            if (rule.minSeverity !== 'Info') notes.push(t('notificationTemplates.recipientsFiltered'));
            if (channel.kind === 'Smtp' && !channel.transportConfigured) {
              notes.push(t('notificationTemplates.recipientsNoTransport'));
            }

            return (
              <List.Item key={rule.channelId} data-channel-id={rule.channelId}>
                {channel.name} — {notes.join('; ')}
              </List.Item>
            );
          })}
        </List>
      </Stack>
    );
  }

  return (
    <Stack gap="xs" data-notification-recipients="list">
      {heading}
      {notice}
      <List size="sm" spacing="xs">
        {enabled.map((rule) => {
          const channel = byId.get(rule.channelId) as NotificationChannel;
          const roleIds = channel.settings.recipientRoleIds ?? [];
          const notes: string[] = [];

          if (roleIds.length === 0) {
            notes.push(t('notificationTemplates.recipientsNoRoles'));
          } else if (roles.data !== undefined) {
            notes.push(
              t('notificationTemplates.recipientsRoles', {
                roles: roleIds.map((id) => roleCode.get(id) ?? `#${String(id)}`).join(', '),
              }),
            );
          } else {
            notes.push(
              t('notificationTemplates.recipientsRoleCount', {
                count: roleIds.length,
              }),
            );
          }

                    // Period events are `Info`; the threshold above lets through only worse events, i.e. not this one.
          if (rule.minSeverity !== 'Info') notes.push(t('notificationTemplates.recipientsFiltered'));
          if (!channel.transportConfigured) notes.push(t('notificationTemplates.recipientsNoTransport'));

          return (
            <List.Item key={rule.channelId} data-channel-id={rule.channelId}>
              {channel.name} — {notes.join('; ')}
            </List.Item>
          );
        })}
      </List>
    </Stack>
  );
}

/** Field value: absent in the translation language - empty (not an English substitution). */
function valueOf(row: UiStringRawRow, isDefault: boolean): string {
  if (row.value !== null) return row.value;

  return isDefault ? row.reference : '';
}

/** Event label - literals, so that the key guard sees every string. */
function eventLabel(kind: TemplatedEvent['eventKind']): string {
  if (kind === 'PeriodGraceStarted') return t('notifications.event.PeriodGraceStarted');
  if (kind === 'SheetSubmitted') return t('notifications.event.SheetSubmitted');
  if (kind === 'SheetReturned') return t('notifications.event.SheetReturned');
  if (kind === 'SheetApproved') return t('notifications.event.SheetApproved');
  if (kind === 'OwnerStandInChanged') return t('notifications.event.OwnerStandInChanged');

  return t('notifications.event.PeriodOpened');
}

function problemText(problem: TemplateProblem | null, key: string, allowed: readonly string[]): string | undefined {
  if (problem === null) return undefined;
  if (problem.kind === 'empty') return t('notificationTemplates.problemEmpty');
  if (problem.kind === 'unknownPlaceholder') {
    return t('notificationTemplates.problemUnknownPlaceholder', {
      names: problem.names.map((name) => `{${name}}`).join(', '),
      allowed: allowed.map((name) => `{${name}}`).join(', '),
    });
  }

  return t('err.ECR-REQ-0422.placeholderMismatch', {
    key,
    expected: problem.expected.join(', '),
    actual: problem.actual.join(', '),
  });
}
