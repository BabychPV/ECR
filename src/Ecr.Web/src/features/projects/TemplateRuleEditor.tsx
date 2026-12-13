import { useEffect, useState, type JSX } from 'react';
import { Button, NumberInput, Radio, Select, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { PeriodPolicyDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { invalidateProjectTemplates, type ProjectTemplateDto } from './projectTemplatesApi';
import { setProjectTemplateRule } from './windowApi';
import {
  RuleKinds,
  dayText,
  ruleDraftOf,
  ruleKindHint,
  ruleKindText,
  ruleProblem,
  ruleRequest,
  sameRule,
  windowLastDay,
  type RuleDraft,
  type RuleKind,
} from './windowModel';

/** Значення поля «автоповернення»: як у системі, увімкнено, вимкнено. */
type Reopen = 'inherit' | 'on' | 'off';

function reopenOf(value: boolean | null): Reopen {
  if (value === null) return 'inherit';
  return value ? 'on' : 'off';
}

/**
 * ✎ project-window (етап 2, §5.3): редактор правила шаблону в проєкті — вид правила, набір зсувів помісячного правила,
 * власне зміщення вікна (не більше проєктного; межу видно) і перевизначення автоповернення після кінця року. Один редактор
 * на два місця: рядок вкладки Templates і доріжка шаблону в календарі політик.
 *
 * ⚠ Перевірки (набір зсувів для помісячного, зміщення від 0 до проєктного) робить і сервер — тут вони лише пояснюють
 * вимкнену «Save» до запиту. Відмову сервера показує банер у діалозі, а не тост.
 */
export function TemplateRuleEditor({
  opened,
  onClose,
  projectId,
  row,
  projectOffsetDays,
  timeZoneId,
  monthlyProject = true,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly projectId: number;
  /** Рядок шаблону, правило якого редагується; закритий діалог тримає останній. */
  readonly row: ProjectTemplateDto | null;
  /** Чинне зміщення вікна проєкту — стеля власного зміщення шаблону. */
  readonly projectOffsetDays: number;
  readonly timeZoneId: string;
  readonly monthlyProject?: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<RuleDraft | null>(null);

  // Чернетка — зі збереженого правила при КОЖНОМУ відкритті: закрите вікно не лишає попередніх правок.
  const rowId = row?.projectTemplateId ?? null;
  useEffect(() => {
    if (opened && row !== null) setDraft(ruleDraftOf(row, projectOffsetDays, monthlyProject));
    // Лише відкриття й інший рядок скидають чернетку: фонове перечитування переліку не має стирати набране.
  }, [opened, rowId]);

  // Набори зсувів — той самий перелік політик, що в «Manage policies» (спільний ключ кешу).
  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: opened,
  });

  const save = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: (target: { readonly id: number; readonly rule: ReturnType<typeof ruleRequest> }) =>
      setProjectTemplateRule(projectId, target.id, target.rule),
    onSuccess: async () => {
      await Promise.all([
        invalidateProjectTemplates(queryClient, projectId),
        queryClient.invalidateQueries({ queryKey: ['periods'] }),
      ]);
      showDone(t('projects.rule.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const current = draft ?? (row === null ? null : ruleDraftOf(row, projectOffsetDays, monthlyProject));
  const problem = current === null ? null : ruleProblem(current, projectOffsetDays);
  const saved = row === null ? null : ruleRequest(ruleDraftOf(row, projectOffsetDays, monthlyProject));
  const changed = current !== null && saved !== null && !sameRule(ruleRequest(current), saved);
  const patch = (change: Partial<RuleDraft>): void => {
    if (current !== null) setDraft({ ...current, ...change });
  };
  const lastDay = row === null ? null : windowLastDay(row.templateWindowEndsAtUtc, timeZoneId);
  const limit = t('projects.rule.windowLimit', { max: projectOffsetDays });

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      title={t('projects.rule.title', { template: row?.templateCode ?? '' })}
      dirty={changed}
    >
      {current !== null && row !== null && (
        <Stack gap="sm" data-template-rule-editor={row.templateCode}>
          <Select
            label={t('projects.rule.kind')}
            description={ruleKindHint(current.kind)}
            allowDeselect={false}
            data={RuleKinds.map((kind) => ({ value: kind, label: ruleKindText(kind) }))}
            value={current.kind}
            onChange={(value) => {
              if (value !== null) patch({ kind: value as RuleKind });
            }}
            data-autofocus
          />

          {current.kind === 'Monthly' && (
            <Select
              required
              label={t('projects.rule.policy')}
              description={t('projects.rule.policyHint')}
              data={(policies.data ?? []).map((policy) => ({ value: String(policy.id), label: policy.code }))}
              value={current.periodPolicyId === null ? null : String(current.periodPolicyId)}
              onChange={(value) => patch({ periodPolicyId: value === null ? null : Number(value) })}
              error={policies.error === null ? undefined : t('projects.rule.policiesFailed')}
            />
          )}

          <Radio.Group
            label={t('projects.rule.window')}
            description={t('projects.rule.windowHint')}
            value={current.ownWindow ? 'own' : 'inherit'}
            onChange={(value) => patch({ ownWindow: value === 'own' })}
          >
            <Stack gap="xs" mt="xs">
              <Radio value="inherit" label={t('projects.rule.windowInherit', { days: projectOffsetDays })} />
              <Radio value="own" label={t('projects.rule.windowOwn')} />
            </Stack>
          </Radio.Group>

          {current.ownWindow && (
            <NumberInput
              label={t('projects.rule.windowDays')}
              description={limit}
              min={0}
              max={projectOffsetDays}
              allowDecimal={false}
              allowNegative={false}
              clampBehavior="none"
              value={current.windowOffsetDays ?? ''}
              onChange={(value) => patch({ windowOffsetDays: typeof value === 'number' ? value : null })}
              error={problem === 'window' ? limit : undefined}
            />
          )}

          {current.kind === 'Monthly' && (
            <Select
              label={t('projects.rule.reopen')}
              description={t('projects.rule.reopenHint')}
              allowDeselect={false}
              data={[
                { value: 'inherit', label: t('projects.rule.reopenInherit') },
                { value: 'on', label: t('projects.rule.reopenOn') },
                { value: 'off', label: t('projects.rule.reopenOff') },
              ]}
              value={reopenOf(current.yearEndAutoReopen)}
              onChange={(value) => patch({ yearEndAutoReopen: value === 'inherit' || value === null ? null : value === 'on' })}
            />
          )}

          {lastDay !== null && (
            <Text size="sm" c="dimmed" data-template-rule-window-end="">
              {t('projects.rule.windowEndsNow', { date: dayText(lastDay) })}
            </Text>
          )}

          {save.error !== null && <ErrorAlert error={save.error} />}

          <DialogFooter wrap="nowrap">
            <Button variant="default" onClick={onClose}>
              {t('common.cancel')}
            </Button>
            <Button
              disabled={problem !== null || !changed}
              loading={saving}
              data-dialog-primary
              onClick={() => {
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` (~200 мс у DOM) правила не зберігає; і один запит за раз.
                if (!opened || save.isPending || problem !== null) return;
                save.mutate({ id: row.projectTemplateId, rule: ruleRequest(current) });
              }}
            >
              {t('common.save')}
            </Button>
          </DialogFooter>
        </Stack>
      )}
    </FormModal>
  );
}
