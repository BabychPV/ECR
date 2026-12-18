import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, List, NumberInput, Radio, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { periodStateLabel } from '@/shared/ui/periodStates';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { projectsQuery } from './allProjects';
import type { ProjectSummary } from './projectYear';
import { changeProjectWindow, previewProjectWindow, type ProjectWindowPreview } from './windowApi';
import { dayText, ruleKindText, windowLastDay } from './windowModel';

/** Найдовша причина, яку приймає сервер (`err.ECR-REQ-0422.windowReasonRequired`). */
const ReasonMaxLength = 300;

/**
 * Наслідки зміни вікна — рівно те, що порахував сервер (`POST …/window/preview`): новий кінець вікна, періоди, стан яких
 * зміниться одразу, шаблони, вікно яких зсунеться, і шаблони, що стали б ширшими за проєкт (тоді збереження відмовить).
 */
function Preview({
  preview,
  periodKind,
  timeZoneId,
}: {
  readonly preview: ProjectWindowPreview;
  readonly periodKind: string;
  readonly timeZoneId: string;
}): JSX.Element {
  const before = preview.current.windowLastDay;
  const after = preview.proposed.windowLastDay;
  // Кінець вікна шаблону сервер віддає виключною межею (UTC) — на екрані це останній день включно, датою майданчика.
  const lastDay = (endsAtUtc: string): string => dayText(windowLastDay(endsAtUtc, timeZoneId) ?? endsAtUtc);

  return (
    <Stack gap="xs">
      <Text size="sm" data-window-preview-end="">
        {before === after
          ? t('projects.window.preview.endSame', { date: dayText(after) })
          : t('projects.window.preview.end', { before: dayText(before), after: dayText(after) })}
      </Text>

      {preview.periods.length === 0 ? (
        <Text size="sm" c="dimmed" data-window-preview-periods-none="">
          {t('projects.window.preview.periodsNone')}
        </Text>
      ) : (
        <div>
          <Text size="sm">{t('projects.window.preview.periods')}</Text>
          <List size="sm" data-window-preview-periods="">
            {preview.periods.map((period) => (
              <List.Item key={period.periodKey}>
                {t('projects.window.preview.period', {
                  period: formatPeriodKey(period.periodKey, periodKind),
                  from: periodStateLabel(period.before),
                  to: periodStateLabel(period.after),
                })}
              </List.Item>
            ))}
          </List>
        </div>
      )}

      {preview.templates.length > 0 && (
        <div>
          <Text size="sm">{t('projects.window.preview.templates')}</Text>
          <List size="sm" data-window-preview-templates="">
            {preview.templates.map((template) => (
              <List.Item key={template.projectTemplateId}>
                {t('projects.window.preview.template', {
                  template: template.templateCode,
                  rule: ruleKindText(template.ruleKind),
                  before: lastDay(template.endsAtBeforeUtc),
                  after: lastDay(template.endsAtAfterUtc),
                })}
              </List.Item>
            ))}
          </List>
        </div>
      )}

      {preview.widerTemplates.length > 0 && (
        <Alert color="statusError" role="alert" title={t('projects.window.preview.blockedTitle')} data-window-preview-blocked="">
          <Text size="sm">{t('projects.window.preview.blockedHint')}</Text>
          <List size="sm">
            {preview.widerTemplates.map((template) => (
              <List.Item key={template.projectTemplateId}>
                {t('projects.window.preview.blockedTemplate', {
                  template: template.templateCode,
                  days: template.windowOffsetDays,
                })}
              </List.Item>
            ))}
          </List>
        </Alert>
      )}
    </Stack>
  );
}

/**
 * ✎ project-window (етап 2, §5.3): діалог «Змінити вікно проєкту» — зміщення («як у системі» або власне число),
 * ОБОВ'ЯЗКОВА причина й перегляд наслідків живцем. Шаблон із вікном, ширшим за нове вікно проєкту, вимикає «Save» —
 * сервер однаково відмовив би `409 templateWindowWider`.
 *
 * ⚠ Збереження робить рівно те, що показав перегляд (так обіцяє сервер); після нього перечитуються перелік проєктів,
 * календарі й шаблони проєкту (їхній кінець вікна).
 */
export function ProjectWindowDialog({
  opened,
  onClose,
  project,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly project: ProjectSummary;
}): JSX.Element {
  const queryClient = useQueryClient();
  const savedOwn = project.windowOffsetDays ?? null;
  const [own, setOwn] = useState(savedOwn !== null);
  const [days, setDays] = useState<number | null>(savedOwn ?? project.effectiveWindowOffsetDays ?? null);
  const [reason, setReason] = useState('');

  // Поля — зі збереженого при КОЖНОМУ відкритті: причина попередньої зміни не має лишатися в полі.
  useEffect(() => {
    if (!opened) return;
    setOwn(savedOwn !== null);
    setDays(savedOwn ?? project.effectiveWindowOffsetDays ?? null);
    setReason('');
    // Лише відкриття скидає поля: фонове перечитування проєкту не має стирати набране.
  }, [opened]);

  const daysValid = !own || (days !== null && Number.isInteger(days) && days >= 0);
  const requested: number | null = own ? days : null;
  // Перегляд — після паузи в наборі, а не на кожну цифру.
  const previewed = useDebouncedFilter(daysValid ? requested : null);
  const settled = previewed === requested;

  const preview = useQuery({
    // ⚠ Ключ ПОЗА префіксом `['projects']`: збереження інвалідує той префікс, і перегляд рахувався б ще раз у діалозі,
    // що закривається.
    queryKey: ['project-window-preview', project.id, previewed],
    queryFn: () => previewProjectWindow(project.id, previewed),
    enabled: opened && daysValid,
    // Перегляд — знімок на мить запиту: повторне відкриття діалогу рахує наново.
    staleTime: 0,
    gcTime: 0,
  });

  const save = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: (target: { readonly offsetDays: number | null; readonly reason: string }) =>
      changeProjectWindow(project.id, target.offsetDays, target.reason),
    onSuccess: async () => {
      await Promise.all([
        // Префікс `['projects']`: перелік проєктів і шаблони проєкту (кінець їхнього вікна).
        queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey }),
        queryClient.invalidateQueries({ queryKey: ['periods'] }),
      ]);
      showDone(t('projects.window.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const changed = requested !== savedOwn;
  const blocked = (preview.data?.widerTemplates.length ?? 0) > 0;
  const reasonGiven = reason.trim().length > 0;
  let disabledReason: string | null = null;
  if (!daysValid) disabledReason = t('projects.window.daysInvalid');
  else if (!changed) disabledReason = t('projects.window.unchanged');
  else if (!settled || preview.data === undefined) disabledReason = t('projects.window.preview.wait');
  else if (blocked) disabledReason = t('projects.window.preview.blockedTitle');
  else if (!reasonGiven) disabledReason = t('projects.window.reasonNeeded');

  // «Як у системі: N» — число системи відоме, коли проєкт уже успадковує або коли його назвав перегляд.
  const systemDays =
    project.windowOffsetSource === 'System'
      ? project.effectiveWindowOffsetDays
      : preview.data?.proposed.windowOffsetSource === 'System'
        ? preview.data.proposed.effectiveWindowOffsetDays
        : undefined;

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      size="lg"
      title={t('projects.window.changeTitle', { project: project.code })}
      dirty={changed || reasonGiven}
    >
      <Stack gap="sm" data-project-window-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.window.changeDesc')}
        </Text>
        <Radio.Group
          label={t('projects.window.offset')}
          description={t('projects.window.offsetHint')}
          value={own ? 'own' : 'inherit'}
          onChange={(value) => setOwn(value === 'own')}
        >
          <Stack gap="xs" mt="xs">
            <Radio
              value="inherit"
              label={
                systemDays === undefined
                  ? t('projects.window.inherit')
                  : t('projects.window.offsetSystem', { days: systemDays })
              }
            />
            <Radio value="own" label={t('projects.window.own')} />
          </Stack>
        </Radio.Group>

        {own && (
          <NumberInput
            label={t('projects.window.ownDays')}
            min={0}
            allowDecimal={false}
            allowNegative={false}
            value={days ?? ''}
            onChange={(value) => setDays(typeof value === 'number' ? value : null)}
            error={daysValid ? undefined : t('projects.window.daysInvalid')}
            data-autofocus
          />
        )}

        <Textarea
          required
          label={t('projects.window.reason')}
          description={t('projects.window.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
        />

        <section aria-labelledby="project-window-preview-title" aria-live="polite" data-window-preview="">
          <Text size="sm" fw={600} id="project-window-preview-title" mb="xs">
            {t('projects.window.preview.title')}
          </Text>
          {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}
          {preview.error === null && (!daysValid || !settled || preview.data === undefined) && (
            <Text size="sm" c="dimmed" data-window-preview-pending="">
              {daysValid ? t('projects.window.preview.wait') : t('projects.window.daysInvalid')}
            </Text>
          )}
          {preview.error === null && daysValid && settled && preview.data !== undefined && (
            <Preview preview={preview.data} periodKind={project.periodKind} timeZoneId={project.timeZoneId} />
          )}
        </section>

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
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` (~200 мс у DOM) вікна не міняє; і один запит за раз.
                if (!opened || save.isPending || disabledReason !== null) return;
                save.mutate({ offsetDays: requested, reason: reason.trim() });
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
