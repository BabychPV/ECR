import { useState, type JSX } from 'react';
import { Anchor, Box, Group, Paper, Progress, Stack, Text, UnstyledButton } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { CurrentUserDto } from '@/api/types';
import { can, MeQueryKey } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { RecalcFailedDocuments } from './RecalcFailedDocuments';
import { inProjects, isRecalcActive, isRecentlyFinished, recalcProgressText, type RecalcProgress } from './recalcProgress';
import { useProjectRecalcProgress } from './useProjectRecalcProgress';

/*
 * ✎ fg6 (human 08.11): every info panel is compact (≤ 2 lines at 1335 px) and collapsible; the collapsed state
 * is remembered for the user (localStorage, every access in try/catch) and shows a summary on one line.
 */
const Prefix = 'ecr.recalcBanner';

/** Storage key for the user (`null` — the profile is not read yet). */
export function bannerStorageKey(userId: number | null, part: string): string {
  return `${Prefix}.${userId === null ? 'anon' : String(userId)}.${part}`;
}

function read(key: string): boolean {
  try {
    return globalThis.localStorage?.getItem(key) === '1';
  } catch {
    return false;
  }
}

function write(key: string, on: boolean): void {
  try {
    if (on) globalThis.localStorage?.setItem(key, '1');
    else globalThis.localStorage?.removeItem(key);
  } catch {
    // Storage is unavailable — the state lives until reload.
  }
}

/** Which recalculations to show in the banner: those in progress and recently finished that the person has not dismissed. */
export function visibleRecalcs(
  items: readonly RecalcProgress[],
  isDismissed: (jobId: string) => boolean,
  now: number,
): RecalcProgress[] {
  // ✎ DOCUX L1 (BUG-5): a row still in progress can be dismissed too — the person decides whether to follow (the document state is told by its chip).
  return items.filter((item) => !isDismissed(item.jobId) && (isRecalcActive(item) || isRecentlyFinished(item, now)));
}

interface ProjectRecalcBannerProps {
  /** Project; `null` — the latest own recalculations of any project (the "All projects" document list). */
  readonly projectId: number | null;
  /**
   * ✎ g2: show recalculations of only these projects (the document list — projects of the selected year); `undefined` — all
   * query rows, as before (document page, Periods).
   */
  readonly onlyProjects?: readonly number[] | undefined;
}

/**
 * ✎ UAT recalc-progress (human 08.11: "how do I understand that the recalculation has finished?"): project recalculation progress,
 * restored from the SERVER on any page where the banner is mounted (document list, Periods, document).
 *
 * ⚠ Self-sufficient (only `projectId`): the same component will move to the Periods tab of the project page.
 */
export function ProjectRecalcBanner({ projectId, onlyProjects }: ProjectRecalcBannerProps): JSX.Element | null {
  const queryClient = useQueryClient();
  const me = queryClient.getQueryData<CurrentUserDto>(MeQueryKey);
  const userId = me?.userId ?? null;
  const collapsedKey = bannerStorageKey(userId, 'collapsed');

  const { items } = useProjectRecalcProgress(projectId);
  const [collapsedState, setCollapsedState] = useState(() => ({ key: collapsedKey, on: read(collapsedKey) }));
  const collapsed = collapsedState.key === collapsedKey ? collapsedState.on : read(collapsedKey);
  const [dismissed, setDismissed] = useState<readonly string[]>([]);
  const isDismissed = (jobId: string): boolean =>
    dismissed.includes(jobId) || read(bannerStorageKey(userId, `dismissed.${jobId}`));

  const shown = visibleRecalcs(inProjects(items, onlyProjects), isDismissed, Date.now());
  if (shown.length === 0) return null;

  const toggle = (): void => {
    write(collapsedKey, !collapsed);
    setCollapsedState({ key: collapsedKey, on: !collapsed });
  };

  return (
    <Stack gap="xs" mb="xs" data-recalc-banners="">
      {shown.map((item) => (
        <RecalcRow
          key={item.jobId}
          item={item}
          collapsed={collapsed}
          onToggle={toggle}
          canSeeJobs={can(me, 'System.ViewHealth')}
          onDismiss={() => {
            write(bannerStorageKey(userId, `dismissed.${item.jobId}`), true);
            setDismissed((list) => [...list, item.jobId]);
          }}
        />
      ))}
    </Stack>
  );
}

function RecalcRow({
  item,
  collapsed,
  onToggle,
  canSeeJobs,
  onDismiss,
}: {
  readonly item: RecalcProgress;
  readonly collapsed: boolean;
  readonly onToggle: () => void;
  readonly canSeeJobs: boolean;
  readonly onDismiss: () => void;
}): JSX.Element {
  const [showFailed, setShowFailed] = useState(false);
  const active = isRecalcActive(item);
  const tone = item.phase === 'failed' || item.phase === 'finishedWithErrors' ? 'statusWarning' : undefined;
  const percent = item.total === null || item.total === 0 ? 0 : Math.round((item.done * 100) / item.total);
  const text = recalcProgressText(item);

  return (
    <Paper
      withBorder
      px="sm"
      py="xs"
      role="status"
      aria-live="polite"
      data-recalc-banner={item.jobId}
      data-recalc-phase={item.phase}
      data-collapsed={collapsed ? 'true' : 'false'}
    >
      {/* ✎ debt-1109 x4: at 375 px the actions did not fit next to the text and stuck out past the edge — the row wraps,
              the actions go under the text on the right; on a wide screen — as before, one line. */}
      <Group gap="xs" wrap="wrap" justify="space-between" data-recalc-head="">
        {/* ✎ debt-1109 F13 (P3 C): the expanded banner WRAPS the text (at 375 px it was cut with "…" and lost N and
                the project name); truncation — only for the collapsed summary, which per fg6 takes one line. */}
        <Text
          size="sm"
          fw={500}
          {...(tone === undefined ? {} : { c: tone })}
          {...(collapsed ? { className: 'ecr-ellipsis' } : {})}
          title={text}
          data-recalc-text=""
          style={{ flex: '1 1 14rem', minWidth: 0, ...(collapsed ? {} : { overflowWrap: 'anywhere' as const }) }}
        >
          {text}
        </Text>
        <Group gap="xs" wrap="wrap" justify="flex-end" ml="auto" data-recalc-actions="">
          {!collapsed && canSeeJobs && (
            <Anchor component={Link} to={`/admin/jobs?mine=1&parent=${encodeURIComponent(item.jobId)}`} size="xs">
              {t('recalcProgress.openJobs')}
            </Anchor>
          )}
          {!collapsed && !active && item.projectId !== null && (
            <Anchor component={Link} to={`/?projectId=${String(item.projectId)}`} size="xs" data-recalc-open-list="">
              {t('recalcProgress.openList')}
            </Anchor>
          )}
          {/* ✎ DOCUX L1 (BUG-5): Dismiss — ALWAYS (both collapsed and while running): the collapsed state is remembered, and
                  without it the band hung for 24 hours with no way to remove it. */}
          <Anchor component="button" type="button" size="xs" onClick={onDismiss} data-recalc-dismiss="">
            {t('recalcProgress.dismiss')}
          </Anchor>
          <UnstyledButton
            onClick={onToggle}
            aria-expanded={!collapsed}
            aria-label={collapsed ? t('recalcProgress.expand') : t('recalcProgress.collapse')}
            data-recalc-toggle=""
            fz="xs"
          >
            {collapsed ? '▸' : '▾'}
          </UnstyledButton>
        </Group>
      </Group>

      {!collapsed && (active || item.failed > 0) && (
        <Group gap="xs" wrap="nowrap" mt="xs">
          {active && (
            <Progress
              value={percent}
              size="sm"
              style={{ flex: 1 }}
              aria-label={t('recalcProgress.progressLabel', { project: item.projectCode })}
            />
          )}
          {item.failed > 0 && (
            <Anchor
              component="button"
              type="button"
              size="xs"
              onClick={() => setShowFailed((value) => !value)}
              aria-expanded={showFailed}
              data-recalc-show-failed=""
            >
              {t('recalcProgress.showFailed', { failed: item.failed })}
            </Anchor>
          )}
        </Group>
      )}

      {!collapsed && showFailed && (
        <Box mt="xs">
          <RecalcFailedDocuments parentJobId={item.jobId} />
        </Box>
      )}
    </Paper>
  );
}
