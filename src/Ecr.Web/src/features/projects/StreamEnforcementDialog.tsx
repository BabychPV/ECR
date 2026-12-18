import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, List, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { projectsQuery } from './allProjects';
import type { ProjectSummary } from './projectYear';
import {
  changeStreamEnforcement,
  previewStreamEnforcement,
  type ProjectStreamEnforcementPreview,
  type ProjectStreamEnforcementViolation,
} from './streamEnforcementApi';
import { dayText } from './windowModel';

/** Найдовша причина, яку приймає сервер (`err.ECR-REQ-0422.streamEnforcementReasonRequired`). */
const ReasonMaxLength = 400;

/** Рядок порушення: потік і те, з чим він конфліктує; інший проєкт без доступу сервер не називає. */
function violationText(violation: ProjectStreamEnforcementViolation): string {
  const project = violation.otherProjectCode ?? null;
  if (project === null) return t('projects.streamRules.violationHidden', { stream: violation.streamCode });
  if (violation.kind === 'TimeZonesDiffer') {
    return t('projects.streamRules.violationTimeZone', {
      stream: violation.streamCode,
      project,
      zone: violation.otherTimeZoneId ?? '',
    });
  }

  return t('projects.streamRules.violationOverlap', {
    stream: violation.streamCode,
    project,
    from: violation.otherPeriodStart == null ? '' : dayText(violation.otherPeriodStart),
    to: violation.otherPeriodEnd == null ? '' : dayText(violation.otherPeriodEnd),
  });
}

/** Підсумок перевірки прив'язок потоків — рівно те, що порахував сервер (`POST …/stream-enforcement/preview`). */
function Check({ preview }: { readonly preview: ProjectStreamEnforcementPreview }): JSX.Element {
  // Довідка, не умова: місяці без єдиного проєкту-власника ввімкненню не заважають.
  const ownerless =
    preview.monthsWithoutOwner > 0 ? (
      <Text size="sm" c="dimmed" data-stream-rules-ownerless="">
        {t('projects.streamRules.ownerlessInfo', { months: preview.monthsWithoutOwner, rows: preview.rowsWithoutOwner })}
      </Text>
    ) : null;

  if (preview.canEnable) {
    return (
      <Stack gap="xs">
        <Text size="sm" data-stream-rules-clean="">
          {t('projects.streamRules.clean')}
        </Text>
        {ownerless}
      </Stack>
    );
  }

  const hiddenCount = preview.totalViolations - preview.violations.length;
  return (
    <Stack gap="xs">
      <Alert color="statusError" role="alert" title={t('projects.streamRules.blockedTitle')} data-stream-rules-blocked="">
        <Text size="sm">{t('projects.streamRules.blockedHint')}</Text>
        <List size="sm">
          {preview.violations.map((violation, index) => (
            // Невидимий інший проєкт не має Id — ключем лишається місце в переліку сервера.
            <List.Item key={`${String(violation.calcSubjectId)}:${String(violation.otherProjectId ?? `h${String(index)}`)}`}>
              {violationText(violation)}
            </List.Item>
          ))}
          {hiddenCount > 0 && <List.Item>{t('projects.streamRules.more', { count: hiddenCount })}</List.Item>}
        </List>
      </Alert>
      {ownerless}
    </Stack>
  );
}

/**
 * ✎ project-window (етап 4, рішення 13.12): діалог перемикання суворих правил потоків на проєкті. Увімкнення — перевірка
 * прив'язок живцем і ОБОВ'ЯЗКОВА причина; порушення вимикають кнопку (сервер однаково відмовив би
 * `409 streamEnforcementViolations`). Вимкнення — лише причина.
 */
export function StreamEnforcementDialog({
  opened,
  onClose,
  project,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly project: ProjectSummary;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  // Напрям фіксується на відкритті: після збереження перелік проєктів перечитується, а діалог ще закривається.
  const [enabling, setEnabling] = useState(project.streamEnforcement !== 'Enforced');

  const preview = useQuery({
    // ⚠ Ключ ПОЗА префіксом `['projects']`: збереження інвалідує той префікс, і перевірка йшла б ще раз у діалозі, що
    // закривається.
    queryKey: ['project-stream-rules-preview', project.id],
    queryFn: () => previewStreamEnforcement(project.id),
    enabled: opened && enabling,
    // Перевірка — знімок на мить запиту: повторне відкриття діалогу рахує наново.
    staleTime: 0,
    gcTime: 0,
  });

  const save = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: (target: { readonly enable: boolean; readonly reason: string }) =>
      changeStreamEnforcement(project.id, target.enable ? 'Enforced' : 'Legacy', target.reason),
    onSuccess: async (_view, target) => {
      await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
      showDone(target.enable ? t('projects.streamRules.enabled') : t('projects.streamRules.disabled'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  // Поля — чисті при КОЖНОМУ відкритті: причина й відмова попередньої спроби не лишаються.
  useEffect(() => {
    if (!opened) return;
    setEnabling(project.streamEnforcement !== 'Enforced');
    setReason('');
    save.reset();
    // Лише відкриття скидає поля: фонове перечитування проєкту не має стирати набране.
  }, [opened]);

  const reasonGiven = reason.trim().length > 0;
  let disabledReason: string | null = null;
  if (enabling && preview.data === undefined) disabledReason = t('projects.streamRules.checking');
  else if (enabling && preview.data?.canEnable !== true) disabledReason = t('projects.streamRules.blockedTitle');
  else if (!reasonGiven) disabledReason = t('projects.streamRules.reasonNeeded');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      size="lg"
      title={
        enabling
          ? t('projects.streamRules.enableTitle', { project: project.code })
          : t('projects.streamRules.disableTitle', { project: project.code })
      }
      dirty={reasonGiven}
    >
      <Stack gap="sm" data-stream-rules-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.streamRules.hint')} {enabling ? t('projects.streamRules.enableDesc') : t('projects.streamRules.disableDesc')}
        </Text>
        {enabling ? (
          <section aria-labelledby="stream-rules-check-title" aria-live="polite" data-stream-rules-check="">
            <Text size="sm" fw={600} id="stream-rules-check-title" mb="xs">
              {t('projects.streamRules.checkTitle')}
            </Text>
            {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}
            {preview.error === null && preview.data === undefined && (
              <Text size="sm" c="dimmed" data-stream-rules-pending="">
                {t('projects.streamRules.checking')}
              </Text>
            )}
            {preview.error === null && preview.data !== undefined && <Check preview={preview.data} />}
          </section>
        ) : (
          <Text size="sm">{t('projects.streamRules.disableText')}</Text>
        )}

        <Textarea
          required
          label={t('projects.streamRules.reason')}
          description={t('projects.streamRules.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
          data-autofocus
        />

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
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` (~200 мс у DOM) правил не міняє; і один запит за раз.
                if (!opened || save.isPending || disabledReason !== null) return;
                save.mutate({ enable: enabling, reason: reason.trim() });
              }}
            >
              {enabling ? t('projects.streamRules.turnOn') : t('projects.streamRules.turnOff')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}
