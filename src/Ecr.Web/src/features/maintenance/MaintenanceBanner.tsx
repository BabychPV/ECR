import type { JSX } from 'react';
import { Box } from '@mantine/core';
import { formatDateTime24 } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { useMaintenanceWindow } from './maintenanceWindowApi';

interface MaintenanceBannerProps {
  /** `false` — do not ask and draw nothing (e.g., the user must change the password first). */
  readonly enabled?: boolean | undefined;
}

/**
 * ✎ project-window (stage 7, portion 2, P7b): the banner of the maintenance window for the nightly move of a year to the archive — for everyone
 * signed in, on any screen.
 *
 * - `Announced` — `info`: the year and start time in the reader's time zone (24-hour format, as in the journals);
 * - `Paused` — `warning`: the move is in progress, background jobs stand still, saving may wait;
 * - no window, the request still running or failed — nothing (the banner must not become news itself).
 *
 * ⚠ No close button: the state changes by itself (announcement → pause → disappears), and a closed banner would hide exactly the pause.
 */
export function MaintenanceBanner({ enabled = true }: MaintenanceBannerProps): JSX.Element | null {
  const query = useMaintenanceWindow(enabled);
  const notice = enabled ? query.data?.window : undefined;
  if (notice === undefined || notice === null) return null;

  const year = String(notice.year);
  if (notice.state === 'Paused') {
    return (
      <Box mb="sm">
        <Banner
          tone="warning"
          title={t('maintenance.window.pausedTitle')}
          text={t('maintenance.window.paused', { year })}
          testId="maintenance-window-banner"
        />
      </Box>
    );
  }

  return (
    <Box mb="sm">
      <Banner
        tone="info"
        title={t('maintenance.window.announcedTitle')}
        text={t('maintenance.window.announced', { year, at: formatDateTime24(notice.startsAtUtc) })}
        testId="maintenance-window-banner"
      />
    </Box>
  );
}
