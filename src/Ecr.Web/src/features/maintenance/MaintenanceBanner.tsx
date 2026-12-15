import type { JSX } from 'react';
import { Box } from '@mantine/core';
import { formatDateTime24 } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { useMaintenanceWindow } from './maintenanceWindowApi';

interface MaintenanceBannerProps {
  /** `false` — не питати й нічого не малювати (напр., користувач має спершу змінити пароль). */
  readonly enabled?: boolean | undefined;
}

/**
 * ✎ project-window (етап 7, порція 2, P7b): банер вікна обслуговування нічного перенесення року в архів — усім, хто
 * увійшов, на будь-якому екрані.
 *
 * - `Announced` — `info`: рік і час старту в поясі читача (24-годинний запис, як у журналах);
 * - `Paused` — `warning`: перенесення йде, фонові задачі стоять, збереження може чекати;
 * - вікна немає, запит ще йде чи не вдався — нічого (банер не повинен сам ставати новиною).
 *
 * ⚠ Без кнопки закриття: стан змінюється сам (оголошення → пауза → зникає), і закритий банер сховав би саме паузу.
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
