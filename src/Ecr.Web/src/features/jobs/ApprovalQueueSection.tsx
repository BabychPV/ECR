import { useState, type JSX } from 'react';
import { Anchor, Button, Card, Group, Stack, Text, UnstyledButton } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatDateTime } from '@/shared/format/datetime';
import { useProjectPeriodName } from '@/features/projects/projectPeriodName';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { toneFills } from '@/shared/ui/StatusBadge';
import { MyTasksSection } from './MyTasksSection';
import { approvalQueueHref, approvalQueueItems, useApprovalQueue, type ApprovalQueueItem } from './useApprovalQueue';

/**
 * The "Awaiting approval" block in the "My tasks" drawer (FR-12.5): submitted sheets that I can approve now.
 *
 * Precedent - `EditAssignmentsSection`: the empty and loading states are silent, a failure is visible with a retry.
 * Approval - on the document page (the button is there); the block only leads to the needed sheet and period.
 * The name of the submitter is escaped React text; `null` (the user no longer exists) is simply not shown.
 * ✎ UAT my-tasks-collapse: the block collapses, and the months of one sheet of one document go in one group row.
 */
export function ApprovalQueueSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigation to a sheet: the drawer closes, otherwise it stays over the document. */
  readonly onNavigate?: () => void;
}): JSX.Element | null {
  const query = useApprovalQueue(opened);
  // ✎ C-09: "Awaiting my approval 10" counts rows, and collapsed month groups showed 2 cards — "show all" expands them.
  const [showAll, setShowAll] = useState(false);

  if (query.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-approval-error">
        {t('myTasks.approval.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void query.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }
  const items = approvalQueueItems(query.data);
  if (items.length === 0) return null;

  return (
    <MyTasksSection
      id="my-tasks-approval"
      title={t('myTasks.approval.title')}
      count={`${String(items.length)}${query.hasNextPage ? '+' : ''}`}
    >
      {hasCollapsibleGroups(items) && (
        <Button
          variant="subtle"
          size="xs"
          onClick={() => setShowAll((value) => !value)}
          data-testid="my-tasks-approval-show-all"
        >
          {showAll ? t('myTasks.approval.collapseAll') : t('myTasks.approval.showAll', { count: String(items.length) })}
        </Button>
      )}
      {groupApprovalItems(items).map((entry) =>
        entry.items.length === 1 ? (
          <ApprovalRow key={itemKey(entry.items[0] as ApprovalQueueItem)} item={entry.items[0] as ApprovalQueueItem} onNavigate={onNavigate} />
        ) : (
          <ApprovalGroup key={entry.key} entry={entry} forceExpanded={showAll} onNavigate={onNavigate} />
        ),
      )}
      {query.hasNextPage && (
        <Button
          variant="subtle"
          size="xs"
          loading={query.isFetchingNextPage}
          onClick={() => void query.fetchNextPage()}
          data-testid="my-tasks-approval-more"
        >
          {t('myTasks.approval.more')}
        </Button>
      )}
    </MyTasksSection>
  );
}

/** Rows of one document and sheet (different months) in server order. */
export interface ApprovalGroupEntry {
  readonly key: string;
  readonly items: readonly ApprovalQueueItem[];
}

/**
 * ✎ UAT my-tasks-collapse: the months of one sheet of one document - one group, in place of its FIRST row
 * (the server order does not change); a single row - a group of one item.
 */
export function groupApprovalItems(items: readonly ApprovalQueueItem[]): readonly ApprovalGroupEntry[] {
  const groups = new Map<string, ApprovalQueueItem[]>();
  for (const item of items) {
    const key = `${String(item.documentId)}:${String(item.sheetDefId)}`;
    const list = groups.get(key);
    if (list === undefined) groups.set(key, [item]);
    else list.push(item);
  }

  return [...groups].map(([key, list]) => ({ key, items: list }));
}

/**
 * ✎ B79 (Q13): the queue row marker `recalculatedAfterSubmission` (the same rule as in the document card); a contract
 * field (`ApprovalQueueItemDto`). `=== true`: a response without the field (older server) — there is simply no marker.
 */
function recalculatedAfterSubmission(item: ApprovalQueueItem): boolean {
  return item.recalculatedAfterSubmission === true;
}

/**
 * ✎ fx-live-leftovers-2 (AC-3): a queue row — by document and sheet name (`documentNameL10n`, `sheetNameL10n`), not by
 * business key and code. Without a name (a document without a name, an older server) — key and code, as before.
 */
export function approvalItemTitle(item: ApprovalQueueItem): string {
  const document = localized(item.documentNameL10n);
  const sheet = localized(item.sheetNameL10n);

  return `${document.length > 0 ? document : item.documentKey} · ${sheet.length > 0 ? sheet : item.sheetCode}`;
}

function itemKey(item: ApprovalQueueItem): string {
  return `${String(item.documentId)}:${String(item.sheetDefId)}:${String(item.periodKey)}`;
}

/** ✎ C-09: whether there are groups of several months — only then does the "show all" button make sense. */
export function hasCollapsibleGroups(items: readonly ApprovalQueueItem[]): boolean {
  return groupApprovalItems(items).some((entry) => entry.items.length > 1);
}

function ApprovalGroup({
  entry,
  forceExpanded,
  onNavigate,
}: {
  readonly entry: ApprovalGroupEntry;
  readonly forceExpanded: boolean;
  readonly onNavigate: (() => void) | undefined;
}): JSX.Element {
  const [expandedOwn, setExpanded] = useState(false);
  const expanded = forceExpanded || expandedOwn;
  const first = entry.items[0] as ApprovalQueueItem;
  const bodyId = `my-tasks-approval-group-${entry.key.replace(':', '-')}`;

  return (
    <Card withBorder padding="xs" data-approval-group={entry.key}>
      <UnstyledButton
        aria-expanded={expanded}
        aria-controls={bodyId}
        onClick={() => setExpanded((value) => !value)}
        data-action="toggle-approval-group"
      >
        <Text size="sm" fw={500}>
          {approvalItemTitle(first)} — {formatCount(entry.items.length, 'myTasks.approval.months')}
        </Text>
        <Text size="xs" c="dimmed">
          {first.projectCode}
        </Text>
      </UnstyledButton>
      <div id={bodyId} hidden={!expanded}>
        <Stack gap="xs" mt="xs">
          {entry.items.map((item) => (
            <ApprovalRow key={itemKey(item)} item={item} onNavigate={onNavigate} />
          ))}
        </Stack>
      </div>
    </Card>
  );
}

function ApprovalRow({
  item,
  onNavigate,
}: {
  readonly item: ApprovalQueueItem;
  readonly onNavigate: (() => void) | undefined;
}): JSX.Element {
  const periodName = useProjectPeriodName();

  return (
    <Card withBorder padding="xs" data-approval-document={item.documentId} data-approval-sheet={item.sheetCode}>
      <Stack gap="xs">
        <div>
          <Text size="sm" fw={500} title={item.documentKey} data-approval-title="">
            {approvalItemTitle(item)}
          </Text>
          <Text size="xs" c="dimmed">
            {item.projectCode} · {periodName(item.periodKey, item)}
          </Text>
          <Text size="xs" c="dimmed">
            {item.submittedByDisplayName === null
              ? t('myTasks.approval.submittedAt', { date: formatDateTime(item.submittedAt) })
              : t('myTasks.approval.submittedBy', {
                  name: item.submittedByDisplayName,
                  date: formatDateTime(item.submittedAt),
                })}
            {item.stepOrdinal !== null && item.stepCount !== null
              && ` · ${t('myTasks.approval.step', { n: String(item.stepOrdinal), count: String(item.stepCount) })}`}
          </Text>
          {/* ✎ B79 (Q13): the sheet numbers were recalculated after submission - the approver sees this already in the queue, before approval. */}
          {recalculatedAfterSubmission(item) && (
            // ⚠ Not a Badge: per KIT.md badges are only `StatusBadge` (server dictionary states), and this is a row marker, not a state.
            // So the text is in the "attention" tone (`toneFills.warning` - a measured token), like the marker on the sheet banner.
            <Text
              size="xs"
              fw={500}
              c={toneFills.warning.text}
              title={t('myTasks.approval.recalculatedHint')}
              data-recalculated-after-submission=""
            >
              {t('myTasks.approval.recalculated')}
            </Text>
          )}
        </div>
        <Group justify="flex-end">
          <Anchor component={Link} to={approvalQueueHref(item, { decide: true })} size="sm" data-action="review" onClick={onNavigate}>
            {t('myTasks.approval.open')}
          </Anchor>
        </Group>
      </Stack>
    </Card>
  );
}
