import { useEffect, useState, type JSX } from 'react';
import { Alert, Badge, Button, Checkbox, Group, List, Modal, Stack, Text, Textarea } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useProjectPeriodName, type ProjectPeriodName } from '@/features/projects/projectPeriodName';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import type { ConfirmedImpact, SourceImpact, SourceImpactAction } from './sourceImpact';

/** How many sheet badges a period shows; the rest — "+N" (a document can have dozens of sheets). */
const MAX_SHEET_BADGES = 20;

/**
 * ✎ D-7: state of the dependent period. `approved` — the period is fully approved (will not be recalculated); `partial` — the period
 * will be recalculated, but some of its sheets are approved and will stay as is (the "approved periods" total counts these too —
 * the badge must not contradict it); `pending` — will be fully recalculated.
 */
function periodState(c: SourceImpact['consumers'][number]): 'approved' | 'partial' | 'pending' {
  if (!c.willRecalculate) return 'approved';

  return c.sheets.some((s) => !s.willRecalculate) ? 'partial' : 'pending';
}

/** Period status key: approved or "will not be recalculated" for another reason (`skipReason`: closed, link does not recalculate, cannot write). */
function statusKey(c: SourceImpact['consumers'][number]): string {
  const state = periodState(c);
  if (state !== 'approved') return `sourceImpact.status.${state}`;

  return c.skipReason === 'closed' || c.skipReason === 'dependentsOff' || c.skipReason === 'notWritable'
    ? `sourceImpact.status.${c.skipReason}`
    : 'sourceImpact.status.approved';
}

/**
 * ✎ Review L2: sheet status. Approved — "approved"; not approved in a period that is NOT recalculated (closed,
 * link disabled, partially approved period with nothing to calculate from) — the period reason, not a false "approved".
 */
function sheetStatusKey(c: SourceImpact['consumers'][number], sheet: SourceImpact['consumers'][number]['sheets'][number]): string {
  if (sheet.willRecalculate) return 'sourceImpact.status.pending';
  if (sheet.approved || c.skipReason === null || c.skipReason === 'approved') return 'sourceImpact.status.approved';

  return statusKey(c);
}

/**
 * ✎ Why a period is in the list (a person: "I changed January, and the window showed 2 more months" — without an explanation). The reason is given by the server with the
 * same rule as the cascade: owner of the changed month, the whole year (why — `wholeYearReason`), a template reads the year, a cross-month
 * formula (which month it reads), the year anchor, a methodology reader pass.
 */
function whyText(c: SourceImpact['consumers'][number], periodName: ProjectPeriodName): string {
  return c.reason === 'crossMonth' && c.readsPeriodKey !== null && c.readsPeriodKey !== undefined
    ? t('sourceImpact.why.crossMonth', { period: periodName(c.readsPeriodKey, c) })
    : t(`sourceImpact.why.${c.reason}`);
}

/**
 * B80 N5 (D-554): dialog of the impact of approving / returning a source sheet on dependent documents.
 *
 * Shows which dependent documents and periods the action will affect and which of them are already approved (an approved period is not
 * recalculated — it will go stale), and then per link policy: `Warn` — confirmation; `ConfirmWithReason` —
 * confirmation with a reason (goes to the security log); `Block` — an explanation of the refusal without a confirm button.
 *
 * ✎ Human decision 19.11: the dialog is ALWAYS shown when there are dependents (`required = false` — information only: who will be
 * recalculated and who will not); for an administrator with the `Calculation.RecalculateApprovedDependents` right — a checkbox "recalculate approved
 * as well" with a mandatory reason. `action = 'edit'` — the first edit of a source sheet in a session: "Continue editing" and
 * "do not ask until the end of the session for this sheet"; for an edit the "and approved" checkbox is executed AFTER the edits are saved.
 *
 * ⛔ Focus on "Cancel" (rule `L6`): `Enter` does not perform the action until the person has read the impact. The confirmation carries
 * the impact fingerprint the person saw — the server will refuse if the impact has changed.
 */
export function SourceImpactModal({
  opened,
  action,
  impact,
  isPending,
  onConfirm,
  onClose,
}: {
  readonly opened: boolean;
  readonly action: SourceImpactAction;
  readonly impact: SourceImpact | null;
  readonly isPending?: boolean | undefined;
  readonly onConfirm: (confirmed: ConfirmedImpact, extras: { readonly suppress: boolean }) => void;
  readonly onClose: () => void;
}): JSX.Element | null {
  const [reason, setReason] = useState('');
  const [recalculateApproved, setRecalculateApproved] = useState(false);
  const [suppress, setSuppress] = useState(false);
  useRestoreFocus(opened);
  const pendingLoading = usePendingLoading(isPending === true);
  const periodName = useProjectPeriodName(impact !== null);

  // ⚠ The reason and checkboxes are cleared on EVERY opening: the reason of the previous action does not sign the next one.
  useEffect(() => {
    if (opened) {
      setReason('');
      setRecalculateApproved(false);
      setSuppress(false);
    }
  }, [opened]);

  if (impact === null) return null;

  const blocked = impact.blocked;
  // The "and approved" checkbox is seen only by someone with the right, and only when there is something to recalculate (approved dependents).
  const mayRecalculateApproved = !blocked && impact.canRecalculateApproved && impact.approvedCount > 0;
  const approvedChecked = mayRecalculateApproved && recalculateApproved;
  const needsReason = (impact.reasonRequired && !blocked) || approvedChecked;
  const trimmed = reason.trim();
  const confirmDisabled = needsReason && trimmed.length === 0;
  // ✎ Human decision 19.11: the dialog is shown ALWAYS when there are dependents; `required = false` — information only.
  const required = impact.required;
  const policyKey = blocked ? 'block' : needsReason ? 'confirmWithReason' : required ? 'warn' : 'info';

  return (
    <Modal opened={opened} onClose={onClose} title={t(`sourceImpact.title.${action}`)} returnFocus={false} size="lg">
      <Stack gap="sm">
        <Text size="sm">
          {required
            ? t(`sourceImpact.intro.${action}`, { approved: impact.approvedCount, total: impact.dependentCount })
            : t(`sourceImpact.intro.info.${action}`, { total: impact.dependentCount })}
        </Text>

        {impact.wholeYearReason !== null && impact.wholeYearReason !== undefined && impact.dependentCount > 0 ? (
          <Text size="sm" data-testid="source-impact-whole-year">
            {t(`sourceImpact.wholeYear.${impact.wholeYearReason}`)}
          </Text>
        ) : null}

        {impact.consumers.length > 0 ? (
          <Stack gap="xs" component="section" aria-label={t('sourceImpact.list')}>
            <Text size="sm" fw={600}>
              {t('sourceImpact.list')}
            </Text>
            {/*
              * ✎ D-7: horizontal scroll of the body (scrollWidth 627 > clientWidth 620). Cause: `List` puts the marker
              * INSIDE (`list-style-position: inside`), while `li` has `white-space: nowrap` — the marker sits on the same line as the
              * `inline-flex` wrapper with badges, and the line does not wrap but goes past the edge by the marker width (≈7 px).
              * A marker outside (in the `withPadding` indent) does not take width from the line — the Group with `wrap` fits in the body.
              */}
            <List
              size="sm"
              spacing={4}
              withPadding
              styles={{ root: { listStylePosition: 'outside' } }}
              data-testid="source-impact-consumers"
            >
              {impact.consumers.map((c) => (
                <List.Item key={`${String(c.documentId)}-${String(c.periodKey)}-${c.bindingCode}`}>
                  <Group gap="xs" wrap="wrap">
                    <Text size="sm" span>
                      {c.projectCode} · {c.documentKey} · {periodName(c.periodKey, c)}
                    </Text>
                    <Badge size="sm" variant="light" color={periodState(c) === 'pending' ? 'statusInfo' : 'statusWarning'}>
                      {t(statusKey(c))}
                    </Badge>
                  </Group>
                  <Text size="xs" c="dimmed" data-testid="source-impact-why">
                    {whyText(c, periodName)}
                  </Text>
                  {c.sheets.length > 1 ? (
                    <Group gap="xs" wrap="wrap" data-testid="source-impact-sheets">
                      {c.sheets.slice(0, MAX_SHEET_BADGES).map((sh) => (
                        <Badge key={sh.sheetDefId} size="xs" variant="outline" color={sh.willRecalculate ? 'statusInfo' : 'statusWarning'}>
                          {sh.sheetCode} · {t(sheetStatusKey(c, sh))}
                        </Badge>
                      ))}
                      {c.sheets.length > MAX_SHEET_BADGES ? (
                        <Text size="xs" span data-testid="source-impact-sheets-more">
                          {t('sourceImpact.sheets.more', { count: c.sheets.length - MAX_SHEET_BADGES })}
                        </Text>
                      ) : null}
                    </Group>
                  ) : null}
                </List.Item>
              ))}
            </List>
          </Stack>
        ) : null}

        {blocked ? (
          <Alert color="statusError" data-testid="source-impact-blocked">
            {t('sourceImpact.policy.block')}
          </Alert>
        ) : (
          <Text size="sm" data-testid={`source-impact-policy-${policyKey}`}>
            {t(`sourceImpact.policy.${policyKey}`)}
          </Text>
        )}

        {mayRecalculateApproved ? (
          <Checkbox
            checked={recalculateApproved}
            onChange={(event) => setRecalculateApproved(event.currentTarget.checked)}
            label={t('sourceImpact.approved.label')}
            description={t('sourceImpact.approved.hint')}
            data-testid="source-impact-approved"
          />
        ) : null}

        {needsReason && !blocked ? (
          <Textarea
            label={t('sourceImpact.reason.label')}
            value={reason}
            onChange={(event) => setReason(event.currentTarget.value)}
            minRows={3}
            autosize
            required
            data-testid="source-impact-reason"
          />
        ) : null}

        {action === 'edit' ? (
          <Checkbox
            checked={suppress}
            onChange={(event) => setSuppress(event.currentTarget.checked)}
            label={t('sourceImpact.suppress.label')}
            data-testid="source-impact-suppress"
          />
        ) : null}

        <Group justify="flex-end" gap="xs">
          <Button variant="default" data-autofocus onClick={onClose} data-testid="source-impact-cancel">
            {t('common.cancel')}
          </Button>
          {blocked ? null : (
            <Button
              {...(required ? { color: 'statusWarning' } : {})}
              loading={pendingLoading}
              disabled={confirmDisabled}
              onClick={() => {
                // ⛔ B145: a closed dialog does not confirm (the closing animation still holds the button in the DOM for ~200 ms).
                if (opened && isPending !== true) {
                  onConfirm(
                    {
                      hash: impact.impactHash,
                      reason: needsReason ? trimmed : null,
                      ...(approvedChecked ? { recalculateApproved: true } : {}),
                    },
                    { suppress },
                  );
                }
              }}
              data-testid="source-impact-confirm"
            >
              {action === 'edit'
                ? t('sourceImpact.confirm.edit')
                : required
                  ? t(`sourceImpact.confirm.${action}`)
                  : t(action === 'approve' ? 'workflow.approve' : 'workflow.reopen')}
            </Button>
          )}
        </Group>
      </Stack>
    </Modal>
  );
}
