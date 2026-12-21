import type { JSX } from 'react';
import { Anchor, Badge, Card, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { useMyEditAssignments } from '@/features/editAssignments/api';
import { editAssignmentHref, sliceLabel } from '@/features/editAssignments/model';
import type { MyEditAssignment } from '@/features/editAssignments/types';
import { MyTasksSection } from './MyTasksSection';

/**
 * The "Assigned to me" and "Awaiting my validation" sections in the "My tasks" drawer (DESIGN-OWNER-EDIT-GRANTS §7).
 *
 * Precedent - `StaleDocumentsSection`: empty/loading states are silent, a refusal is visible.
 * ⚠ `404`/`403` from the server (there are no handovers on this stand yet) - an empty state, not an error (`getMyEditAssignments`):
 * otherwise the "My tasks" drawer would write "failed to load" to EVERY user. The data is only
 * the caller's rows. The status is text (not colour alone); the return comment is escaped React text.
 */
export function EditAssignmentsSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigate to the document: the drawer closes, otherwise it stays on top of it. */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const query = useMyEditAssignments(opened);

  if (query.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-edit-error">
        {t('myTasks.edit.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void query.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }
  const data = query.data;
  if (data === undefined) return null;

  return (
    <>
      <AssignmentGroup
        id="my-tasks-assigned"
        title={t('myTasks.assignToFill')}
        items={data.assignedToMe}
        validate={false}
        onNavigate={onNavigate}
      />
      <AssignmentGroup
        id="my-tasks-validation"
        title={t('myTasks.awaitingValidation')}
        items={data.awaitingMyValidation}
        validate
        onNavigate={onNavigate}
      />
      {/* ✎ P-1129-ACCESS (AC-9): sent to the owner — a reference (it can be withdrawn in the document); not counted in the counter. */}
      <AssignmentGroup
        id="my-tasks-sent"
        title={t('myTasks.sentToOwner')}
        items={data.sentByMe ?? []}
        validate={false}
        onNavigate={onNavigate}
      />
    </>
  );
}

function AssignmentGroup({
  id,
  title,
  items,
  validate,
  onNavigate,
}: {
  readonly id: string;
  readonly title: string;
  readonly items: readonly MyEditAssignment[];
  readonly validate: boolean;
  readonly onNavigate: (() => void) | undefined;
}): JSX.Element | null {
  if (items.length === 0) return null;

  return (
    <MyTasksSection id={id} title={title} count={items.length}>
      {items.map((item) => (
        <Card withBorder padding="xs" key={item.assignmentId} data-edit-assignment={item.assignmentId}>
          <Stack gap="xs">
            <Group justify="space-between" wrap="nowrap" gap="xs">
              <div>
                <Text size="sm" fw={500}>
                  {item.documentKey}
                </Text>
                <Text size="xs" c="dimmed">
                  {sliceLabel(item.slice)}
                  {item.status === 'Filled' && item.statusChangedAt != null
                    && ` · ${t('myTasks.edit.filledAt', { date: formatDateTime(item.statusChangedAt) })}`}
                </Text>
              </div>
              {/* ✎ P-1129-ACCESS (AC-12): the deadline has passed - the handover no longer opens the document; the mark is text, not colour alone. */}
              {item.isOverdue === true ? (
                <Badge variant="light" color="statusError" data-testid="edit-assignment-overdue">
                  {t('myTasks.edit.status.Overdue')}
                </Badge>
              ) : (
                <Badge variant={item.status === 'Returned' ? 'filled' : 'light'} color={statusColor(item.status)}>
                  {statusLabel(item.status)}
                </Badge>
              )}
            </Group>
            {item.isOverdue === true && item.expiresAt != null && (
              <Text size="xs" data-testid="edit-assignment-overdue-text">
                {t('myTasks.edit.overdueText', { date: formatDateTime(item.expiresAt), owner: item.delegatedByDisplayName })}
              </Text>
            )}
            {item.status === 'Returned' && item.returnReason != null && item.returnReason !== '' && (
              <Text size="xs" data-testid="edit-assignment-return-reason">
                {t('myTasks.edit.returnedBy', { reason: item.returnReason })}
              </Text>
            )}
            {item.note != null && item.note !== '' && (
              <Text size="xs" c="dimmed">
                {item.note}
              </Text>
            )}
            <Group justify="flex-end" gap="md">
              {validate && (
                <Anchor component={Link} to={editAssignmentHref(item.documentId, true)} size="sm" data-action="validate" onClick={onNavigate}>
                  {t('myTasks.edit.validate')}
                </Anchor>
              )}
              {item.isOverdue !== true && (
                <Anchor component={Link} to={editAssignmentHref(item.documentId, false)} size="sm" data-action="open" onClick={onNavigate}>
                  {t('myTasks.edit.open')}
                </Anchor>
              )}
            </Group>
          </Stack>
        </Card>
      ))}
    </MyTasksSection>
  );
}

/** Marking of the state: `Returned` - warn, `Filled` - info, `Assigned` - neutral (we do not use a green "all is well"). */
function statusColor(status: MyEditAssignment['status']): string {
  if (status === 'Returned') return 'yellow';
  if (status === 'Filled') return 'blue';

  return 'gray';
}

/** Literals of keys, not a template: the catalogue guards search for `t('…')` statically. */
function statusLabel(status: MyEditAssignment['status']): string {
  if (status === 'Returned') return t('myTasks.edit.status.Returned');
  if (status === 'Filled') return t('myTasks.edit.status.Filled');

  return t('myTasks.edit.status.Assigned');
}
