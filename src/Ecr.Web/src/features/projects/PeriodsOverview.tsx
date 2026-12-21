import { type JSX } from 'react';
import { Box, Button, Group, SimpleGrid, Stack, Text, Title, UnstyledButton } from '@mantine/core';
import type { PeriodCalendarDto } from '@/api/types';
import { formatCount, formatPeriodKey } from '@/shared/format';
import { wholeDaysUntil } from '@/shared/siteMoment';
import { effectivePeriodState, lockedSinceOf } from './periodEffective';
import { StatusBadge, statusKey } from '@/shared/ui/StatusBadge';
import { t } from '@/shared/i18n';

/**
 * UI-33 — year month tiles on the project's Periods tab (`docs/design/hybrid/screens-ops.js`).
 *
 * ✎ Projects (layout 08.11): the metrics strip and the "All projects · current period" table were replaced by the
 * `/projects` list (`ProjectsPage`) — here remain the year tiles and the month label rules.
 *
 * ⚠ A separate module behind `lazy()` from the page: the `PeriodsPage` chunk is near the `D-132` limit.
 *
 * ⛔ What was NOT taken from the layout (card UI-33, decision 1): the main action "Open
 * October" / "Close now" — a period is opened and closed by `PeriodStateJob`, and
 * the person only reopens a closed one with a reason ("Reopen" button in the
 * page calendar). The "Not submitted" and "Late edits" columns — there is no per-project
 * data in the API (`PeriodCalendarDto`, `campaign/summary` do not carry them),
 * and an empty "0" column would be untrue (`D15-06`).
 */

/** Date label in the site time zone; supplied by the page (`siteMomentText`) so the zone rule lives in one place. */
export type SiteDate = (value: string, zone: string, inclusiveEnd: boolean) => string | null;

type Period = PeriodCalendarDto['periods'][number];

/**
 * The project's current period: the one marked `isCurrent` (`D-77`), otherwise the first
 * open one, otherwise the first in grace. `null` — none.
 */
export function currentPeriodOf(calendar: PeriodCalendarDto): Period | null {
  return (
    calendar.periods.find((period) => period.isCurrent) ??
    calendar.periods.find((period) => period.state === 'Open') ??
    calendar.periods.find((period) => period.state === 'Grace') ??
    null
  );
}

/**
 * Whole days until the hard close (`endsAt` is an exclusive boundary). `0` — the last
 * day is today. `null` — the period accepts no data (not `Open`/`Grace`).
 */
export function daysLeft(period: Period, now: number): number | null {
  if (period.state !== 'Open' && period.state !== 'Grace') return null;

  // ✎ UAT 08.11 (e2): the lock boundary has already passed — there are no days "until close" (not "closes today").
  if (effectivePeriodState(period, now) === 'Closed') return null;

  return wholeDaysUntil(period.endsAt, now);
}

function closesText(days: number): string {
  return days === 0 ? t('periods.tile.closesToday') : formatCount(days, 'periods.tile.closesIn');
}

/**
 * Tile explanation row: what is happening with the period now and until when (layout `perNote`).
 *
 * ✎ Pass2 item 6 (human walkthrough 07.11, P3): in a project not in the `Active` state (draft, archive) nobody opens periods —
 * `PeriodStateJob` handles only active ones — so "opens Jan 1, 2026" on the tile promised a date that had already passed and
 * will not come. `projectStatus` unset — behaviour as before (an active project).
 */
export function periodNote(
  period: Period,
  calendar: PeriodCalendarDto,
  siteDate: SiteDate,
  now: number,
  projectStatus?: string,
): string {
  const zone = calendar.timeZoneId;

  if (period.state === 'Scheduled' && projectStatus !== undefined && projectStatus !== 'Active') {
    return projectStatus === 'Draft' ? t('periods.tile.notOpenDraft') : t('periods.tile.notOpenInactive');
  }
  const end = siteDate(period.endsAt, zone, true) ?? '';

  // ✎ UAT 08.11 (e2): "Locked since 17 Mar 2026", not "closes today" for a past boundary — the effective state.
  if (effectivePeriodState(period, now) === 'Closed') {
    return t('periods.tile.lockedSince', { date: siteDate(lockedSinceOf(period), zone, false) ?? '' });
  }

  if (period.reopenedUntil !== null && (period.state === 'Open' || period.state === 'Grace')) {
    // ✎ AN-178: the reopen deadline is EXCLUSIVE (by default — the site's midnight), so the date is the last day when it is still
    // possible (`inclusiveEnd`), like "Nov 11, 11:59 PM" in the month strip (`siteUntilText`); until then midnight of the 12th — "until Nov 12".
    return t('periods.tile.reopened', { date: siteDate(period.reopenedUntil, zone, true) ?? '' });
  }

  if (period.state === 'Grace') return t('periods.tile.grace', { date: end });

  if (period.state === 'Open') {
    const days = daysLeft(period, now) ?? 0;

    return `${closesText(days)} · ${end}`;
  }

  if (period.state === 'Scheduled') {
    // ⚠ `startsAt` is already `ComputedOpenAt` (`PeriodStart + OpenOffsetDays`, `GetPeriodCalendarHandler`):
    // the policy offset must not be added a second time (N4-01).
    return t('periods.tile.opens', { date: siteDate(period.startsAt, zone, false) ?? '' });
  }

  return t('periods.tile.readOnly');
}

interface PeriodYearTilesProps {
  readonly calendar: PeriodCalendarDto;
  readonly projectCode: string;
  /** Project status (`Draft`/`Active`/`Archived`); not `Active` — tiles do not promise opening dates (Pass2 item 6). */
  readonly projectStatus?: string | undefined;
  readonly siteDate: SiteDate;
  /**
   * ✎ debt-1109 i4-P3: "Locked · N document(s) reopened until …" of a closed month with exceptions (the same line as in
   * the calendar below); `null`/absent — no exceptions. Tiles used to show just "Locked since …".
   */
  readonly reopenedNote?: ((periodKey: number) => string | null) | undefined;
  /** Key of the highlighted tile (`aria-pressed`). */
  readonly selectedKey: number | null;
  readonly onPick: (periodKey: number) => void;
  /**
   * ✎ Reopen on a tile (human 27.11): the month table is collapsed into "Details", and "Reopen" lived only in it. Supplied by the page only
   * when the person is allowed (`Period.Reopen` + the Manage grant) — the same dialog and the same condition as in the table; without it
   * there is no action on tiles. Shown only on an effectively closed month.
   */
  readonly onReopen?: ((periodId: number) => void) | undefined;
  /** Month label for the action name "Reopen <Month YYYY>"; by default — the tile label. */
  readonly reopenCaption?: ((period: Period) => string) | undefined;
}

/**
 * Year period tiles of the project's current period (layout: `.ops-year`,
 * `.ops-month`). A click highlights this period's row in the calendar below, where
 * the actions on it are.
 */
export function PeriodYearTiles({
  calendar,
  projectCode,
  projectStatus,
  siteDate,
  reopenedNote,
  selectedKey,
  onPick,
  onReopen,
  reopenCaption,
}: PeriodYearTilesProps): JSX.Element | null {
  const now = Date.now();
  const year = currentPeriodOf(calendar)?.year ?? calendar.periods.at(-1)?.year;
  if (year === undefined) return null;

  const periods = calendar.periods.filter((period) => period.year === year);

  return (
    <Box component="section" mb="md" aria-labelledby="periods-year-title" data-testid="periods-year">
      <Title order={2} size="h5" id="periods-year-title" mb="xs">
        {t('periods.year.title', { project: projectCode, year })}
      </Title>

      <SimpleGrid cols={{ base: 2, xs: 3, md: 4, lg: 6 }} spacing="xs" role="group" aria-labelledby="periods-year-title">
        {periods.map((period) => {
          const caption = formatPeriodKey(period.periodKey, calendar.periodKind);
          // ✎ UAT 08.11 (e3): the tile shows the same EFFECTIVE state as the grid.
          const shown = effectivePeriodState(period, now);
          const state = t(statusKey('period', shown));
          const reopened = shown === 'Closed' ? (reopenedNote?.(period.periodKey) ?? null) : null;
          const note = reopened ?? periodNote(period, calendar, siteDate, now, projectStatus);
          const pressed = selectedKey === period.periodKey;
          const canReopen = onReopen !== undefined && shown === 'Closed';

          // ⛔ We do not nest `<button>` in `<button>`: the action is a sibling element of the tile, not a descendant (so a click on it
          // does not reach `onPick` even without `stopPropagation`; it stays in case the tile is ever turned into a clickable node).
          return (
            <Box key={period.periodKey} pos="relative">
            <UnstyledButton
              data-period-tile={period.periodKey}
              data-state={shown}
              data-tile-reopened={reopened === null ? undefined : ''}
              aria-pressed={pressed}
              aria-label={`${caption}, ${state}. ${note}`}
              onClick={() => onPick(period.periodKey)}
              p="xs"
              // Room for the action row so it does not overlap the tile note.
              {...(canReopen ? { pb: 'calc(var(--mantine-spacing-xs) + 1.5rem)' } : {})}
              w="100%"
              // ⚠ "Not yet open" — a dashed border, as in the layout (`.ops-month.notopened`), not
              // transparency: `opacity: 0.75` sank the muted text to 3.34:1 (batch-2-a, defect 5).
              style={{
                border: `1px ${period.state === 'Scheduled' && !pressed ? 'dashed' : 'solid'} ${pressed ? 'var(--mantine-primary-color-filled)' : 'var(--mantine-color-default-border)'}`,
                borderRadius: 'var(--mantine-radius-sm)',
              }}
            >
              <Stack gap="xs" align="flex-start">
                <Group gap="xs" wrap="nowrap">
                  <Text size="sm" fw={600}>
                    {caption}
                  </Text>
                  {period.isCurrent && (
                    <Text span size="xs" c="dimmed">
                      · {t('periods.tile.now')}
                    </Text>
                  )}
                </Group>
                {/* The exceptions row itself says "Locked" — without a badge, as in the calendar. */}
                {reopened === null && <StatusBadge kind="period" state={shown} quiet={shown !== 'Grace'} />}
                <Text size="xs" c="dimmed">
                  {note}
                </Text>
              </Stack>
            </UnstyledButton>
            {canReopen && (
              <Button
                size="xs"
                variant="subtle"
                pos="absolute"
                bottom={4}
                right={4}
                data-tile-reopen={period.periodKey}
                aria-label={t('periods.tile.reopenAria', { period: (reopenCaption?.(period) ?? caption) })}
                onClick={(event) => {
                  event.stopPropagation();
                  onReopen(period.id);
                }}
              >
                {t('periods.tile.reopen')}
              </Button>
            )}
            </Box>
          );
        })}
      </SimpleGrid>
    </Box>
  );
}
