import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Divider, NumberInput, Radio, Stack, Switch, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { RolloverRecipientsEditor } from './rollover/RolloverRecipientsEditor';
import {
  fetchProjectRolloverSettings,
  projectRolloverDefaultsKey,
  projectRolloverKey,
  saveProjectRolloverDefaults,
  saveProjectRolloverSettings,
  type ProjectRolloverView,
} from './rolloverApi';

/** Межі N і K — ті самі, що на сервері (`ProjectRolloverSettings.MinDays/MaxDays`, `CK_Project_RolloverLeadDays`). */
export const RolloverMinDays = 1;
export const RolloverMaxDays = 366;

/** Ціле число днів у межах. */
export function rolloverDaysValid(days: number | null, min = RolloverMinDays, max = RolloverMaxDays): days is number {
  return days !== null && Number.isInteger(days) && days >= min && days <= max;
}

type EnabledChoice = 'inherit' | 'on' | 'off';

const choiceOf = (enabled: boolean | null): EnabledChoice => (enabled === null ? 'inherit' : enabled ? 'on' : 'off');
const enabledOf = (choice: EnabledChoice): boolean | null => (choice === 'inherit' ? null : choice === 'on');

/**
 * ✎ project-window (етап 5, §8.5): налаштування переходу року на проєкті — чи створювати чернетку наступного року саму
 * (як у системі / так / ні) і за скільки днів до кінця року (як у системі / власне число).
 * `PUT /api/v1/projects/{id}/rollover/settings`; `null` — «як у системі».
 */
export function ProjectRolloverDialog({
  opened,
  onClose,
  projectId,
  projectCode,
  view,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly projectId: number;
  readonly projectCode: string;
  readonly view: ProjectRolloverView;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [enabled, setEnabled] = useState<EnabledChoice>(choiceOf(view.rolloverEnabled));
  const [own, setOwn] = useState(view.rolloverLeadDays !== null);
  const [days, setDays] = useState<number | null>(view.rolloverLeadDays ?? view.effectiveRolloverLeadDays);

  const [filled, setFilled] = useState(true);

  // Поля — зі збереженого при КОЖНОМУ відкритті; фонове перечитування набраного не стирає.
  useEffect(() => {
    if (!opened) setFilled(false);
  }, [opened]);
  useEffect(() => {
    if (!opened || filled) return;
    setEnabled(choiceOf(view.rolloverEnabled));
    setOwn(view.rolloverLeadDays !== null);
    setDays(view.rolloverLeadDays ?? view.effectiveRolloverLeadDays);
    setFilled(true);
  }, [opened, filled, view]);

  const save = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: (settings: { enabled: boolean | null; leadDays: number | null }) =>
      saveProjectRolloverSettings(projectId, settings),
    onSuccess: (next) => {
      queryClient.setQueryData(projectRolloverKey(projectId), next);
      showDone(t('projects.rollover.settings.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const leadDays = own ? days : null;
  const daysValid = !own || rolloverDaysValid(days);
  const changed = enabledOf(enabled) !== view.rolloverEnabled || leadDays !== view.rolloverLeadDays;
  const range = t('projects.rollover.settings.daysRange', { min: RolloverMinDays, max: RolloverMaxDays });

  let disabledReason: string | null = null;
  if (!daysValid) disabledReason = range;
  else if (!changed) disabledReason = t('projects.rollover.settings.unchanged');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      title={t('projects.rollover.settings.dialogTitle', { project: projectCode })}
      dirty={changed}
    >
      <Stack gap="sm" data-project-rollover-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.rollover.settings.changeDesc')}
        </Text>
        <Radio.Group
          label={t('projects.rollover.settings.enabled')}
          description={t('projects.rollover.settings.enabledHint')}
          value={enabled}
          onChange={(value) => setEnabled(value as EnabledChoice)}
        >
          <Stack gap="xs" mt="xs">
            <Radio value="inherit" label={t('projects.rollover.settings.inherit')} />
            <Radio value="on" label={t('projects.rollover.settings.enabledOn')} />
            <Radio value="off" label={t('projects.rollover.settings.enabledOff')} />
          </Stack>
        </Radio.Group>

        <Radio.Group
          label={t('projects.rollover.settings.leadDays')}
          description={t('projects.rollover.settings.leadDaysHint')}
          value={own ? 'own' : 'inherit'}
          onChange={(value) => setOwn(value === 'own')}
        >
          <Stack gap="xs" mt="xs">
            <Radio value="inherit" label={t('projects.rollover.settings.inherit')} />
            <Radio value="own" label={t('projects.rollover.settings.ownDays')} />
          </Stack>
        </Radio.Group>

        {own && (
          <NumberInput
            label={t('projects.rollover.settings.ownDays')}
            description={range}
            min={RolloverMinDays}
            max={RolloverMaxDays}
            allowDecimal={false}
            allowNegative={false}
            value={days ?? ''}
            onChange={(value) => setDays(typeof value === 'number' ? value : null)}
            error={daysValid ? undefined : range}
          />
        )}

        {save.error !== null && <ErrorAlert error={save.error} />}

        <DialogFooter wrap="nowrap">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <DisabledReason reason={disabledReason}>
            <Button
              disabled={disabledReason !== null}
              loading={saving}
              data-dialog-primary
              onClick={() => {
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` нічого не міняє; і один запит за раз.
                if (!opened || save.isPending || disabledReason !== null) return;
                save.mutate({ enabled: enabledOf(enabled), leadDays });
              }}
            >
              {t('common.save')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}

/**
 * ✎ project-window (етап 5, §8.1/§8.5): системні типові переходу року — головний перемикач `Projects.Rollover.Enabled`,
 * N (за скільки днів до кінця року створювати чернетку) і K (за скільки днів до 1 січня нагадати про неактивовану).
 * `GET/PUT /api/v1/settings/project-rollover`, глобальне `Project.Manage`.
 *
 * ⚠ Перемикач діє на ВСІ проєкти, що йдуть «як у системі» (власне значення проєкту має перевагу —
 * `ProjectRolloverRunner`): попередження про це видно завжди, а не лише при вимиканні.
 * ✎ 15.12: під налаштуваннями — системні типові отримувачі сповіщень (`RolloverRecipientsEditor` без `projectId`, те саме
 * глобальне `Project.Manage`); у редактора своя кнопка збереження, кнопка діалогу зберігає лише перемикач і дні.
 */
export function ProjectRolloverDefaultsDialog({
  opened,
  onClose,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const settings = useQuery({
    queryKey: projectRolloverDefaultsKey,
    queryFn: fetchProjectRolloverSettings,
    enabled: opened,
    staleTime: 0,
  });
  const saved = settings.data;

  const [enabled, setEnabled] = useState(true);
  const [lead, setLead] = useState<number | null>(null);
  const [reminder, setReminder] = useState<number | null>(null);
  const [filled, setFilled] = useState(false);
  // ✎ 15.12: незбережена чернетка отримувачів теж «незбережене» діалогу (закриття питає підтвердження).
  const [recipientsDirty, setRecipientsDirty] = useState(false);

  // Поля — зі збереженого при КОЖНОМУ відкритті (щойно воно прочитане); фонове перечитування набраного не стирає.
  useEffect(() => {
    if (!opened) {
      setFilled(false);
      setRecipientsDirty(false);
    }
  }, [opened]);
  useEffect(() => {
    if (!opened || filled || saved === undefined) return;
    setEnabled(saved.enabled);
    setLead(saved.leadDays);
    setReminder(saved.reminderDays);
    setFilled(true);
  }, [opened, filled, saved]);

  const save = useMutation({
    meta: { handled: true },
    mutationFn: saveProjectRolloverDefaults,
    onSuccess: async (next) => {
      queryClient.setQueryData(projectRolloverDefaultsKey, next);
      // Чинні значення проєктів «як у системі» змінились.
      await queryClient.invalidateQueries({ queryKey: ['project-rollover'] });
      showDone(t('projects.rollover.defaults.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const min = saved?.minDays ?? RolloverMinDays;
  const max = saved?.maxDays ?? RolloverMaxDays;
  const range = t('projects.rollover.settings.daysRange', { min, max });
  const leadValid = rolloverDaysValid(lead, min, max);
  const reminderValid = rolloverDaysValid(reminder, min, max);
  const changed =
    saved !== undefined && (enabled !== saved.enabled || lead !== saved.leadDays || reminder !== saved.reminderDays);

  let disabledReason: string | null = null;
  if (saved === undefined) disabledReason = t('projects.rollover.defaults.loading');
  else if (!leadValid || !reminderValid) disabledReason = range;
  else if (!changed) disabledReason = t('projects.rollover.settings.unchanged');

  return (
    <FormModal opened={opened} onClose={onClose} title={t('projects.rollover.defaults.title')} dirty={changed || recipientsDirty} size="lg">
      <Stack gap="sm" data-project-rollover-defaults-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.rollover.defaults.actionDesc')}
        </Text>
        <Text size="sm" c="dimmed">
          {t('projects.rollover.defaults.hint')}
        </Text>

        {settings.error !== null && <ErrorAlert error={settings.error} onRetry={() => void settings.refetch()} />}

        <Switch
          label={t('projects.rollover.defaults.enabled')}
          disabled={saved === undefined}
          checked={enabled}
          onChange={(event) => setEnabled(event.currentTarget.checked)}
        />
        <Alert color="statusWarning" variant="light" data-rollover-defaults-warning="">
          {t('projects.rollover.defaults.enabledWarning')}
        </Alert>

        <NumberInput
          label={t('projects.rollover.defaults.leadDays')}
          description={range}
          min={min}
          max={max}
          allowDecimal={false}
          allowNegative={false}
          disabled={saved === undefined}
          value={lead ?? ''}
          onChange={(value) => setLead(typeof value === 'number' ? value : null)}
          error={saved === undefined || leadValid ? undefined : range}
        />
        <NumberInput
          label={t('projects.rollover.defaults.reminderDays')}
          description={t('projects.rollover.defaults.reminderHint')}
          min={min}
          max={max}
          allowDecimal={false}
          allowNegative={false}
          disabled={saved === undefined}
          value={reminder ?? ''}
          onChange={(value) => setReminder(typeof value === 'number' ? value : null)}
          error={saved === undefined || reminderValid ? undefined : range}
        />

        {save.error !== null && <ErrorAlert error={save.error} />}

        {opened && (
          <>
            <Divider />
            <div data-rollover-defaults-recipients="">
              <RolloverRecipientsEditor onDirtyChange={setRecipientsDirty} />
            </div>
          </>
        )}

        <DialogFooter wrap="nowrap">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <DisabledReason reason={disabledReason}>
            <Button
              disabled={disabledReason !== null}
              loading={saving}
              data-dialog-primary
              onClick={() => {
                if (!opened || save.isPending || disabledReason !== null || lead === null || reminder === null) return;
                save.mutate({ enabled, leadDays: lead, reminderDays: reminder });
              }}
            >
              {t('common.save')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}
