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
 * Канали сповіщень (`BE-33`, екран `/admin/notifications`).
 *
 * ⛔ Секрет каналу сюди не приходить НІКОЛИ — сервер віддає лише `hasSecret`
 * (`NotificationChannelView`). Тому й поле секрету тут не «редагування
 * значення», а ЗАМІНА: показати нічого, записати нове, або прибрати.
 *
 * ⚠ Канал без секрету показано попередженням, а не мовчазним порожнім місцем:
 * такий канал існує, ввімкнений і НЕ доставить нічого — а це рівно той стан,
 * про який дізнаються в момент, коли сповіщення були потрібні.
 */
export function ChannelsPanel(): JSX.Element {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<ChannelDraft | null>(null);
  const [secretFor, setSecretFor] = useState<NotificationChannel | null>(null);
  const [secret, setSecret] = useState('');

  // ✎ C-05 (тестер 06.12): відмова про введене — під полем каналу, а не тостом після Save.
  // `form` — відмова без відомого поля: рядком над формою каналу, а не під довільним полем.
  const [draftErrors, setDraftErrors] = useState<Partial<Record<ChannelField | 'form', string | undefined>>>({});
  const [secretError, setSecretError] = useState<string | null>(null);
  const editDraft = (next: ChannelDraft | null, field?: ChannelField): void => {
    setDraft(next);
    if (next === null) setDraftErrors({});
    else if (field !== undefined) setDraftErrors((current) => ({ ...current, [field]: undefined, form: undefined }));
  };

  // ⛔ R-06/X-01: канал видалявся одним натисканням, без питання й без
  // відгуку. Видалений канал — це сповіщення, які перестають доходити, і
  // людина дізнається про це не з екрана, а з тиші.
  const [removing, setRemoving] = useState<NotificationChannel | null>(null);
  // ⛔ U-3 (аудит 2026-11): стерти адресу вебхука — незворотно (сервер її не віддає), тож через підтвердження з назвою
  // каналу, як і видалення каналу.
  const [clearingSecret, setClearingSecret] = useState(false);

  const channels = useQuery({
    queryKey: NotificationChannelsKey,
    queryFn: listNotificationChannels,
  });

  /*
   * ⛔ Ключ — `NotificationChannelsKey` з `api.ts`, СПІЛЬНИЙ із
   * `RulesMatrixPanel`: інвалідація за власним ключем цього компонента не
   * зачепила б кеш іншого споживача тих самих даних, і той показував би старе
   * до випадкового ремаунту (був дефект — див. коментар біля константи).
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

  // ⚠ `ФВ-14.26`: спінер на кнопці — лише після 100 мс дії, не з першого кадру.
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
     * ⛔ `ok: false` — це ВІДПОВІДЬ каналу, а не помилка запиту (сервер віддає
     * `200` з причиною всередині), тож вона й показується як відповідь.
     * Причину беремо з каталогу, коли сервер назвав `messageKey`, і сирим
     * текстом сервера — коли ні: власного «не вдалося» тут бути не може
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
        ⛔ Директива D15 §0, правило L10: відмова `GET …/channels` НЕ робить
        таблицю порожньою. Порожній перелік каналів читається як «сповіщення не
        налаштовані», і адміністратор заводить канал, який уже є, — а на
        сусідній вкладці та сама відмова ще й забирає вісь матриці правил.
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
        // ⛔ `X-19`: п'ять колонок + чотири кнопки дій робили рядок ширшим за
        // сторінку при 1280 px, і вона скролилась ГОРИЗОНТАЛЬНО ЦІЛКОМ — разом
        // із заголовком і кнопкою «Add channel» над таблицею. `KIT.md` §6.5:
        // сторінка не скролиться горизонтально, широке — у власному
        // `overflow:auto` (той самий прийом, що й `SecurityPage`/`RoleMatrix`,
        // `PeriodsPage` — аудит-пас 5).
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
                      ⛔ Секрет каналу читає РІВНО ОДИН відправник — `TeamsWebhookSender`,
                      і для нього це сама адреса вебхука (без неї він відмовляє:
                      «адресу вебхука не задано»). `SmtpChannelSender` секрету
                      каналу не торкається взагалі — пароль бере транспорт процесу.
                      Тому для пошти тут не «немає секрету» (це читалося б як
                      незавершене налаштування), а «не застосовується».

                      ⚠ Для Teams навпаки: відсутня адреса — саме попередження.
                      Канал ввімкнений і не доставить нічого, а дізнаються про це
                      тоді, коли сповіщення були потрібні.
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
                      {/* ⚠ `notifications.editChannel`, а не спільний
                          `common.edit`: такого ключа в каталозі немає, і
                          заводити спільний рядок заради одного екрана означало б
                          вирішувати за всі інші, як у них зветься ця дія. */}
                      <Button size="xs" variant="subtle" onClick={() => editDraft(draftOf(channel))}>
                        {t('notifications.editChannel')}
                      </Button>
                      {/* ⚠ Дія є лише там, де секрет справді читають: для пошти
                          збережене значення нікуди не піде, а кнопка обіцяла б
                          налаштування. */}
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

            {/* ⚠ Транспорт задається лише при створенні: сервер його не міняє
                (`UpdateNotificationChannelRequest` цього поля не має), і
                показаний вибір обіцяв би те, чого не станеться. */}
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
              ⛔ Форма показує РІВНО ті поля, які сервер справді читає, і це
              перевірено в коді відправників, а не за назвами в контракті:
              `SmtpChannelSender` бере з каналу `settings.Recipients` і
              `settings.Title` (префікс теми), а транспорт — сервер, відправника
              й пароль — із конфігурації ПРОЦЕСУ (`Smtp:Host`, `Smtp:From`).
              Полів `host`/`port`/`from`/`useTls` немає ні тут, ні в контракті
              видачі, а у вхідному вони дають `422` (`c3652cee`).

              ⚠ Звідки транспорт — каже сервер (`transportFromConfiguration`),
              коли канал уже є. Для нового каналу відповіді ще немає, тож там
              лишається статична підказка: вигадати ознаку наперед означало б
              сказати за сервер.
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

            {/* ⚠ Поле одне (`settings.title`), а значить різне: у листі це
                ПРЕФІКС теми (`SmtpChannelSender.SubjectOf`), у Teams —
                заголовок картки (`TeamsWebhookSender.TitleOf`). Тому підпис і
                підказка залежать від транспорту. */}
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
            {/* ⛔ Чинного значення тут не показано й показати нічим: сервер
                адреси не віддає (лише ознаку `hasSecret`). Тому підпис
                говорить про ЗАМІНУ, а не про правку.

                ⚠ Названо й межу сервера: хост вебхука перевіряється переліком
                дозволених суфіксів, і недозволений дає `422 ECR-REQ-0422` —
                дізнатися про це з мовчазної відмови було б дорожче. */}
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
 * Чернетка каналу у формі: рядки, бо форма працює з текстом, а не з `null`.
 *
 * ⚠ Полів `host`/`port`/`from`/`useTls` тут НЕМАЄ навмисно: сервер відхиляє
 * їх `422 ECR-REQ-0422` (`notificationChannelTransportFromConfiguration`).
 *
 * ⚠ `transportFromConfiguration` і `transportConfigured` — ознаки з ВІДПОВІДІ
 * сервера, на сервер вони не їдуть; `null` — канал ще не створено, і сервер
 * про нього нічого не казав.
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
 * Чернетка → несекретні параметри.
 *
 * ⚠ Порожній рядок їде як `null`, а не як `''`: `''` у налаштуваннях означав
 * би «задано порожнім», і сервер зберіг би саме це.
 *
 * ⛔ Тип повернення — `NotificationChannelSettings` (видача: лише `recipients`
 * і `title`), а не ширший `NotificationChannelSettingsInput`: так `host`,
 * доданий сюди, не скомпілюється, а не поїде на сервер по `422`.
 */
function settingsOf(draft: ChannelDraft): NotificationChannelSettings {
  if (draft.kind === 'Smtp') {
    return {
      recipients: draft.recipients
        .split(',')
        .map((one) => one.trim())
        .filter((one) => one.length > 0),
      // ⚠ Ролі їдуть ЗАВЖДИ: PUT замінює їх цілком, тож без цього поля кожне збереження каналу стирало б їх.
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

/** Під яке поле каналу лягає відмова сервера (поле чи ключ відмови); `null` — поле невідоме (рядок над формою). */
function channelFieldOf(field: string | null, messageKey: string | null): ChannelField | null {
  const hint = `${field ?? ''} ${messageKey ?? ''}`.toLowerCase();
  if (hint.includes('recipient') || hint.includes('role')) return 'recipients';
  if (hint.includes('title') || hint.includes('subject')) return 'title';
  if (hint.includes('name')) return 'name';

  return null;
}
