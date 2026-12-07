import { useState, type JSX } from 'react';
import { Anchor, Button, Card, Group, Stack, Text, UnstyledButton } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatDateTime } from '@/shared/format/datetime';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { toneFills } from '@/shared/ui/StatusBadge';
import { MyTasksSection } from './MyTasksSection';
import { approvalQueueHref, approvalQueueItems, useApprovalQueue, type ApprovalQueueItem } from './useApprovalQueue';

/**
 * Блок «До погодження» у шухляді «My tasks» (ФВ-12.5): подані аркуші, які я можу затвердити зараз.
 *
 * Прецедент - `EditAssignmentsSection`: порожній і завантажувальний стани мовчать, відмова видима з повтором.
 * Затвердження - на сторінці документа (кнопка там); блок лише веде на потрібний аркуш і період.
 * Ім'я того, хто подав, - екранований текст React; `null` (користувача вже немає) просто не показується.
 * ✎ UAT my-tasks-collapse: блок згортається, а місяці одного аркуша одного документа - одним рядком-групою.
 */
export function ApprovalQueueSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Перехід на аркуш: шухляда закривається, інакше лишається поверх документа. */
  readonly onNavigate?: () => void;
}): JSX.Element | null {
  const query = useApprovalQueue(opened);
  // ✎ C-09: «Awaiting my approval 10» рахує рядки, а згорнуті групи-місяці показували 2 картки — «показати всі» розгортає їх.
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

/** Рядки одного документа й аркуша (різні місяці) у порядку сервера. */
export interface ApprovalGroupEntry {
  readonly key: string;
  readonly items: readonly ApprovalQueueItem[];
}

/**
 * ✎ UAT my-tasks-collapse: місяці одного аркуша одного документа - одна група, на місці свого ПЕРШОГО рядка
 * (порядок сервера не міняється); одиночний рядок - група з одного елемента.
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
 * ✎ B79 (Q13): позначка рядка черги `recalculatedAfterSubmission` (те саме правило, що в картці документа); поле
 * контракту (`ApprovalQueueItemDto`). `=== true`: відповідь без поля (старіший сервер) — позначки просто немає.
 */
function recalculatedAfterSubmission(item: ApprovalQueueItem): boolean {
  return item.recalculatedAfterSubmission === true;
}

/**
 * ✎ fx-live-leftovers-2 (AC-3): рядок черги — назвою документа й аркуша (`documentNameL10n`, `sheetNameL10n`), а не
 * бізнес-ключем і кодом. Без назви (документ без назви, старіший сервер) — ключ і код, як доти.
 */
export function approvalItemTitle(item: ApprovalQueueItem): string {
  const document = localized(item.documentNameL10n);
  const sheet = localized(item.sheetNameL10n);

  return `${document.length > 0 ? document : item.documentKey} · ${sheet.length > 0 ? sheet : item.sheetCode}`;
}

function itemKey(item: ApprovalQueueItem): string {
  return `${String(item.documentId)}:${String(item.sheetDefId)}:${String(item.periodKey)}`;
}

/** ✎ C-09: чи є групи з кількох місяців — лише тоді кнопка «показати всі» має сенс. */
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
  return (
    <Card withBorder padding="xs" data-approval-document={item.documentId} data-approval-sheet={item.sheetCode}>
      <Stack gap="xs">
        <div>
          <Text size="sm" fw={500} title={item.documentKey} data-approval-title="">
            {approvalItemTitle(item)}
          </Text>
          <Text size="xs" c="dimmed">
            {item.projectCode} · {formatPeriodKey(item.periodKey) || String(item.periodKey)}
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
          {/* ✎ B79 (Q13): числа аркуша перераховано після подання - погоджувач бачить це ще в черзі, до затвердження. */}
          {recalculatedAfterSubmission(item) && (
            // ⚠ Не Badge: за KIT.md бейджі - лише `StatusBadge` (стани словника сервера), а це ознака рядка, не стан.
            // Тому текст у тоні «увага» (`toneFills.warning` - виміряний токен), як позначка на банері аркуша.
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
