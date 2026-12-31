import { Suspense, useRef, useState, type JSX } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart, PanelNotLoaded } from '@/shared/ui/lazyPart';
import { useMyTasks } from './useMyTasks';
import { activeJobCount } from './myTasks';
import { useMyEditAssignments } from '@/features/editAssignments/api';
import { pendingEditAssignmentCount } from '@/features/editAssignments/model';
import { useApprovalQueue } from './useApprovalQueue';
import { useReturnedSheets } from './useReturnedSheets';
import { useProjectTasks } from './useProjectTasks';
import { permitTaskItems, usePermitTaskCount } from './usePermitTasks';
import { CountBadge } from '@/shared/ui/CountBadge';
import { preloadPart } from '@/shared/ui/partFailures';

/**
 * Entry to the "My tasks" drawer from the app header (`UI-07`, `UX-09`).
 *
 * ⛔ Permissions are NOT checked here, and this is not an oversight. Directive No. 15, backend,
 * §BE-08: "the 'My tasks' drawer in the header (all roles)". The button cannot show
 * other people's jobs by construction: the request goes with `mine=true`, and the owner is taken by the server
 * from the session (`JobsController.List`), not by the client from a parameter. A condition like
 * `can(me, 'System.ViewHealth')` would hide from most users exactly
 * the list that `Q-156` deliberately released from this right — i.e. it would
 * bring back `W-09`: "closed the tab — the ready file is unreachable".
 *
 * ⛔ The drawer itself — ONLY via a dynamic `import()`. The shell is part of the budget
 * of every route (`D-132`), so only this file stays in the static bundle:
 * the button, the badge and the list request. A static import of `MyTasksDrawer`
 * here is a defect, and `__tests__/MyTasksLauncher.test.tsx` catches it.
 */
const loadDrawer = () => import('./MyTasksDrawer');

const MyTasksDrawer = lazyPart(async () => ({
  default: (await loadDrawer()).MyTasksDrawer,
}), DialogNotLoaded);

/** Chunk warm-up on intent (hover/focus); a failure is no reason to crash. */

// The "Needs recalculation" block is a separate chunk: its requests and code are needed only by an open drawer.
const StaleDocumentsSection = lazyPart(async () => ({
  default: (await import('./StaleDocumentsSection')).StaleDocumentsSection,
}), PanelNotLoaded);

// Transferred months (EA-5c) are likewise a separate chunk.
const ApprovalQueueSection = lazyPart(async () => ({
  default: (await import('./ApprovalQueueSection')).ApprovalQueueSection,
}), PanelNotLoaded);

// ✎ D-449: "Returned for rework" is a separate chunk, like the neighbouring blocks.
const ReturnedSheetsSection = lazyPart(async () => ({
  default: (await import('./ReturnedSheetsSection')).ReturnedSheetsSection,
}), PanelNotLoaded);

// ✎ project-window (stage 6, §9 item 5): "Project tasks" is a separate chunk, like the neighbouring blocks.
const ProjectTasksSection = lazyPart(async () => ({
  default: (await import('./ProjectTasksSection')).ProjectTasksSection,
}), PanelNotLoaded);

// ✎ AC-22, F295: permits to renew are a separate chunk (the permit list model is needed only by an open drawer).
const ExpiringPermitsSection = lazyPart(async () => ({
  default: (await import('./ExpiringPermitsSection')).ExpiringPermitsSection,
}), PanelNotLoaded);

// In whose place the person works: a separate chunk, asked only when the drawer is open.
const StandInTasksSection = lazyPart(async () => ({
  default: (await import('./StandInTasksSection')).StandInTasksSection,
}), PanelNotLoaded);

const EditAssignmentsSection = lazyPart(async () => ({
  default: (await import('./EditAssignmentsSection')).EditAssignmentsSection,
}), PanelNotLoaded);

// ✎ TC: @mentions in table chats are likewise a separate chunk, the request goes only when the drawer is open.
const MentionTasksSection = lazyPart(async () => ({
  default: (await import('@/features/tableChat/MentionTasksSection')).MentionTasksSection,
}), PanelNotLoaded);

function prefetchDrawer(): void {
  preloadPart(loadDrawer);
}

export function MyTasksLauncher(): JSX.Element {
  /*
   * ⛔ `L2`: the drawer is closed by default — the initial value is `false`, and
   * there is no path by which it would open by itself. The state is local, not in the address:
   * the explanation is in the header of `MyTasksDrawer.tsx` (a shared `?panel=` would close
   * the page's drawer beneath it).
   */
  const [opened, setOpened] = useState(false);

  // The drawer mounts with the first opening and then stays (closing animation).
  const [requested, setRequested] = useState(false);

  // RC15-E: the drawer mounts already open (a lazy chunk), and Mantine's `returnFocus` does not see the "closed → open"
  // transition - it does not remember the opener, and after Esc the focus fell to body (WCAG 2.4.3). We return it ourselves.
  const opener = useRef<HTMLButtonElement | null>(null);

  const tasks = useMyTasks();
  const active = activeJobCount(tasks.data);

  // Transfers are a SEPARATE indicator: the "active background jobs" badge does not change its meaning (DESIGN-OWNER-EDIT-GRANTS §7, M0).
  const edit = useMyEditAssignments(opened);
  const pendingEdits = pendingEditAssignmentCount(edit.data);

  /*
   * ✎ D-449 (human decision 24.10: "My tasks" is what is expected of ME now): "Pending approval" and "Returned for
   * rework" go into the same "waiting for you" badge as transferred months, - as one number.
   * ⚠ Cheap: the same requests and keys as in the drawer blocks (first page, `limit=50`), with no loading of the rest -
   * beyond a page "50+" is shown. The hooks are light modules without UI: the drawer chunk is not pulled by the counter (budget D-132).
   * After workflow actions the keys are reset by `SheetActions` (`refresh`).
   */
  const approvals = useApprovalQueue(opened);
  const returned = useReturnedSheets(opened);
  // ✎ project-window (stage 6): project tasks - the same "waiting for you" addend.
  const projectTasks = useProjectTasks(opened);
  // F295: permits to renew - asked only for who may renew them.
  const permitTasks = usePermitTaskCount(opened);
  /*
   * F354: at a large site their number may come late, or not at all while the database is busy. ⛔ Until it is known the number of the other tasks is
   * "at least", never the whole; and with nothing else to show, a failure is "?" and not an empty button. After a failure the
   * number from before it does not count either: it would be shown as a new one. The same while the server still searches (`isPartial`):
   * the permits it names are certain, more may come.
   */
  const permits = permitTasks.isError ? undefined : permitTasks.data;
  const permitsUnknown = permits === undefined ? permitTasks.isError || permitTasks.isFetching : permits?.isPartial === true;
  const nothingKnown = permitTasks.isError || permits?.isPartial === true;
  const waiting =
    pendingEdits +
    loadedItemCount(approvals.data) +
    loadedItemCount(returned.data) +
    loadedItemCount(projectTasks.data) +
    permitTaskItems(permits).length;
  const waitingMore =
    approvals.hasNextPage || returned.hasNextPage || projectTasks.hasNextPage || permits?.hasMore === true || permitsUnknown;
  const waitingText = waiting === 0 && nothingKnown ? '?' : `${String(waiting)}${waitingMore ? '+' : ''}`;
  const showsWaiting = waiting > 0 || nothingKnown;

  const label = t('jobs.myTasks');

  return (
    <>
      <Button
        ref={opener}
        variant="default"
        aria-label={label}
        aria-haspopup="dialog"
        onClick={() => {
          setRequested(true);
          setOpened(true);
        }}
        onMouseEnter={prefetchDrawer}
        onFocus={prefetchDrawer}
        leftSection={<TasksIcon />}
        rightSection={
          /*
           * ⚠ The badge has its OWN accessible name, not just the number:
           * a reader would otherwise announce the button as "My tasks 2", and "2" would mean
           * nothing. The number stays visible — that is the indicator from `UX-09`.
           *
           * ⛔ Zero is not drawn at all. A "0" badge is noise that forces
           * reading it every time just to make sure: nothing is happening.
           */
          active > 0 || showsWaiting ? (
            <Group gap="xs" wrap="nowrap">
              {active > 0 && (
                <CountBadge
                  count={active}
                  size="sm"
                  color="brand"
                  aria-label={t('jobs.myTasksActive', { n: active })}
                  data-my-tasks-active={String(active)}
                />
              )}
              {showsWaiting && (
                <CountBadge
                  count={waitingText}
                  size="sm"
                  variant="outline"
                  color="brand"
                  aria-label={t('myTasks.waitingBadge', { n: waitingText })}
                  data-my-tasks-waiting={waitingText}
                />
              )}
            </Group>
          ) : null
        }
      >
        <Text span size="xs" visibleFrom="sm">
          {label}
        </Text>
      </Button>

      {requested && (
        <Suspense fallback={null}>
          <MyTasksDrawer
            opened={opened}
            onClose={() => setOpened(false)}
            // After the closing animation ends (the focus trap is already released): deterministic, no timer.
            onExited={() => opener.current?.focus()}
            jobs={tasks.data}
            isPending={tasks.isPending}
            error={tasks.error}
            onRetry={() => void tasks.refetch()}
            staleSection={
              <>
                <Suspense fallback={null}>
                  <StandInTasksSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                {/* ✎ D-449: returned work - the most urgent for the author, hence first. */}
                <Suspense fallback={null}>
                  <ReturnedSheetsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <MentionTasksSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <ApprovalQueueSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <EditAssignmentsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <ProjectTasksSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <StaleDocumentsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
                <Suspense fallback={null}>
                  <ExpiringPermitsSection opened={opened} onNavigate={() => setOpened(false)} />
                </Suspense>
              </>
            }
          />
        </Suspense>
      )}
    </>
  );
}

/**
 * ✎ D-449: how many rows have already been loaded by the pages of the "waiting for me" list.
 * ⚠ The button is in the header of EVERY route: a corrupted response (not a page object) must not bring down the header, so a page
 * without an `items` array counts as zero and does not throw during render.
 */
function loadedItemCount(data: { readonly pages: readonly unknown[] } | undefined): number {
  let count = 0;
  for (const page of data?.pages ?? []) {
    const items = (page as { readonly items?: unknown } | null)?.items;
    if (Array.isArray(items)) count += items.length;
  }
  return count;
}

/** List with a tick — the same line style as in `shared/ui/navIcons.tsx`. */
function TasksIcon(): JSX.Element {
  return (
    <svg
      width={16}
      height={16}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.75}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d="M4 7h11" />
      <path d="M4 12h8" />
      <path d="M4 17h6" />
      <path d="m16 15 2 2 4-4" />
    </svg>
  );
}
