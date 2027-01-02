import { usePeriodName } from '@/features/documents/documentPeriod';
import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { useRef, useState, type JSX } from 'react';
import { Button, Group, Paper, Popover, Stack, Text } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { useSession } from '@/shared/session/useSession';
import { showApiError } from '@/shared/ui/notify';
import { useFillEditAssignment, useMyEditAssignments, useRecallEditAssignment } from './api';
import { sliceLabel } from './model';
import type { MyEditAssignment } from './types';

interface ExecutorStripProps {
  readonly documentId: number;
  /** Period open in the document: after «Filled» its slices are re-read (`cellPermissions`). */
  readonly periodKey: number;
}

/**
 * Executor strip above the document table (EA-5b, §8 of the «Month handover» project).
 *
 * Shows only this document's own handovers: «Month handed over to you: January [Filled]», «Returned by the owner: <comment>»,
 * «Filled - awaiting validation». No handovers (an ordinary user, the owner) - no strip at all.
 *
 * ⛔ The strip decides NOTHING about rights. Grey cells and the hint (`deny.AssignmentFilled`) come from the
 * server's `cellPermissions`; there is no new colour or new cell state here - the «filled» state is drawn by the same
 * existing grey. The client does not compute rights.
 *
 * ⚠ `role="status"` on `Paper`, not on `Alert`: Mantine `Alert` overrides any role with `alert` (a screen reader
 * would announce the state change with an interruption). The «Handed over → Filled» transition is announced politely, without interrupting the reader. After
 * the press the button disappears, so focus moves to the strip itself (`tabIndex=-1`) - otherwise it would fall into `body`.
 * The owner's text and the return comment are plain text (React escapes), the length is limited by the server.
 */
export function ExecutorStrip({ documentId, periodKey }: ExecutorStripProps): JSX.Element | null {
  const mine = useMyEditAssignments();
  const periodName = usePeriodName();
  // «View only» simulation: «Filled» is an action on behalf of the executor, in simulation mode it is absent (as in the EditAssignmentsAction menu).
  const simulating = useSession().data?.isSimulation === true;
  const fill = useFillEditAssignment(documentId, periodKey);
  const fillLoading = usePendingLoading(fill.isPending);
  // ✎ P-1129-ACCESS (AC-9): «Recall» of what was sent — until the owner has approved.
  const recall = useRecallEditAssignment(documentId, periodKey);
  const recallLoading = usePendingLoading(recall.isPending);
  const host = useRef<HTMLDivElement>(null);
  const [confirming, setConfirming] = useState<number | null>(null);

  // One response shape for everyone (the «My tasks» drawer reads the same request): the document is chosen here, on the client.
  // ✎ AC-12: overdue - only in «My tasks» (sending is no longer possible: the server will refuse).
  const items = [...(mine.data?.assignedToMe ?? []), ...(mine.data?.sentByMe ?? [])].filter(
    (item) => item.documentId === documentId && item.isOverdue !== true,
  );
  if (items.length === 0) return null;

  const markFilled = (assignment: MyEditAssignment): void => {
    if (fill.isPending) return;
    fill.mutate(assignment.assignmentId, {
      onSuccess: () => {
        setConfirming(null);
        host.current?.focus();
      },
      onError: (error) => {
        setConfirming(null);
        showApiError(error);
      },
    });
  };

  // ✎ DOCUX L7 (priority 7: a standing reminder; F444: news from another person goes before it): «month handed over to you» — in the messages row; «Mark as filled» and comments — in Status.
  const open = items.filter((item) => item.status !== 'Filled').length;
  return (
    <NoticeSlot
      id="executor-strip"
      priority={7}
      tone="info"
      text={t('document.notices.assignedToYou', { count: Math.max(open, items.length) })}
      testId="notice-executor"
    >
    <Paper
      ref={host}
      tabIndex={-1}
      p="sm"
      radius="sm"
      bg={items.some((item) => item.status !== 'Filled') ? 'var(--mantine-color-brand-light)' : 'var(--mantine-color-gray-light)'}
      role="status"
      data-testid="executor-strip"
    >
      <Stack gap="xs">
        {items.map((item) => {
          const label = sliceLabel(item.slice, periodName);
          const canFill = item.status !== 'Filled' && !simulating;
          const canRecall = item.status === 'Filled' && !simulating;

          return (
            <Group
              key={item.assignmentId}
              justify="space-between"
              align="center"
              wrap="wrap"
              gap="xs"
              data-testid="executor-strip-row"
              data-status={item.status}
            >
              <Stack gap="xs">
                <Text size="sm" data-testid="executor-strip-text">
                  {textOf(item, label)}
                </Text>
                {item.status === 'Assigned' && hasText(item.note) && (
                  <Text size="xs" c="dimmed" data-testid="executor-strip-note">
                    {t('editAssign.bar.note', { note: item.note })}
                  </Text>
                )}
              </Stack>
              {canRecall && (
                <Button
                  variant="default"
                  size="xs"
                  loading={recallLoading && recall.variables === item.assignmentId}
                  onClick={() => {
                    if (recall.isPending) return;
                    recall.mutate(item.assignmentId, {
                      onSuccess: () => host.current?.focus(),
                      onError: showApiError,
                    });
                  }}
                  data-testid="executor-strip-recall"
                >
                  {t('editAssign.bar.recall')}
                </Button>
              )}
              {canFill && (
                <Popover
                  opened={confirming === item.assignmentId}
                  onChange={(open) => setConfirming(open ? item.assignmentId : null)}
                  trapFocus
                  returnFocus
                  withArrow
                  position="bottom-end"
                >
                  <Popover.Target>
                    <Button
                      variant="default"
                      size="xs"
                      aria-haspopup="dialog"
                      aria-expanded={confirming === item.assignmentId}
                      onClick={() => setConfirming(confirming === item.assignmentId ? null : item.assignmentId)}
                      data-testid="executor-strip-fill"
                    >
                      {t('editAssign.bar.markFilled')}
                    </Button>
                  </Popover.Target>
                  <Popover.Dropdown role="dialog" aria-label={t('editAssign.bar.markFilled')}>
                    <Stack gap="xs" maw={320}>
                      <Text size="sm">{t('editAssign.bar.confirmFill', { slice: label })}</Text>
                      <Group justify="flex-end" gap="xs">
                        <Button variant="subtle" size="xs" onClick={() => setConfirming(null)}>
                          {t('common.cancel')}
                        </Button>
                        <Button
                          size="xs"
                          loading={fillLoading}
                          onClick={() => markFilled(item)}
                          data-testid="executor-strip-fill-confirm"
                        >
                          {t('editAssign.bar.markFilled')}
                        </Button>
                      </Group>
                    </Stack>
                  </Popover.Dropdown>
                </Popover>
              )}
            </Group>
          );
        })}
      </Stack>
    </Paper>
    </NoticeSlot>
  );
}

function hasText(value: string | null | undefined): value is string {
  return typeof value === 'string' && value.trim() !== '';
}

function textOf(item: MyEditAssignment, slice: string): string {
  switch (item.status) {
    case 'Assigned':
      return t('editAssign.bar.assigned', { slice });
    case 'Returned':
      return hasText(item.returnReason)
        ? t('editAssign.bar.returned', { slice, reason: item.returnReason })
        : t('editAssign.bar.returnedNoReason', { slice });
    case 'Filled':
      return t('editAssign.bar.filled', { slice });
    default:
      // Unknown status of a new server: neutral text, not an empty string.
      return t('editAssign.bar.assigned', { slice });
  }
}
