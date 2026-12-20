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

/** Value of the "auto-return" field: as in the system, enabled, disabled. */
type Reopen = 'inherit' | 'on' | 'off';

function reopenOf(value: boolean | null): Reopen {
  if (value === null) return 'inherit';
  return value ? 'on' : 'off';
}

/**
 * ✎ project-window (stage 2, §5.3): template rule editor in a project — rule kind, offset set of a monthly rule,
 * own window offset (not more than the project's; the limit is visible) and an override of auto-return after the year end. One editor
 * for two places: the Templates tab row and the template lane in the policy calendar.
 *
 * ⚠ The checks (offset set for monthly, offset from 0 to the project's) are also done by the server — here they only explain
 * the disabled "Save" before the request. A server refusal is shown by a banner in the dialog, not a toast.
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
  /** The template row whose rule is edited; a closed dialog keeps the last one. */
  readonly row: ProjectTemplateDto | null;
  /** Effective project window offset — the ceiling of the template's own offset. */
  readonly projectOffsetDays: number;
  readonly timeZoneId: string;
  readonly monthlyProject?: boolean;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<RuleDraft | null>(null);

  // The draft comes from the stored rule on EVERY opening: a closed window does not keep earlier edits.
  const rowId = row?.projectTemplateId ?? null;
  useEffect(() => {
    if (opened && row !== null) setDraft(ruleDraftOf(row, projectOffsetDays, monthlyProject));
    // Only opening and a different row reset the draft: a background re-read of the list must not erase what was typed.
  }, [opened, rowId]);

  // Offset sets — the same policy list as in "Manage policies" (shared cache key).
  const policies = useQuery({
    queryKey: ['period-policies'],
    queryFn: () => apiFetch<PeriodPolicyDto[]>('/api/v1/projects/period-policies'),
    enabled: opened,
  });

  const save = useMutation({
    // The refusal is shown by the dialog banner — the global toast does not duplicate it.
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
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` (~200 ms in the DOM) does not save the rule; and one request at a time.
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
