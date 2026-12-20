import type { JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { CampaignOverview } from '@/features/campaign/CampaignOverview';
import { t } from '@/shared/i18n';
import { PageHeader } from '@/shared/ui/PageHeader';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { useUrlNumber } from '@/shared/ui/useUrlState';
import { currentPeriodKey } from '@/shared/format/currentPeriodKey';

/**
 * Campaign overview (`BE-22`; ✎ campaign-attention - mockup ★): whether the campaign is on plan, which documents
 * need attention and why.
 *
 * ⚠ The route is closed by the `Report.ViewCampaign` right (`routes.ts`, `RouteGuard`);
 * a server refusal at the request level (the right was revoked mid-session) is drawn by
 * `AsyncBoundary` as a separate "no permission" state.
 *
 * ⚠ The period is in the form the API accepts: `Year*100 + Number`
 * (`GET /campaign/documents?periodKey`), and lives in the address so that a link to the
 * overview can be shared.
 */
export function CampaignOverviewPage(): JSX.Element {
  const [urlPeriod, setPeriodKey] = useUrlNumber('periodKey');
  const periodKey = urlPeriod ?? currentPeriodKey();

  return (
    <Stack gap="lg">
      <PageHeader
        title={t('campaign.title')}
        actions={
          // ⛔ UI-06: `NumberInput` → `PeriodPicker` (`DIRECTIVE-15-FRONTEND.md:129`).
          // The `periodKey` format and its place in the address are UNCHANGED: `setPeriodKey`
          // accepts `number | null` just as the old handler did
          // (`typeof value === 'number' ? value : null` - the same as what
          // `PeriodPicker.onChange` already gives), so it is substituted directly.
          <PeriodPicker size="xs" miw={110} value={periodKey} onChange={setPeriodKey} />
        }
      />

      {/* ⛔ Not a restriction but its absence - and a person must know they see other people's projects. */}
      <Text size="sm" c="dimmed">
        {t('campaign.scopeHint')}
      </Text>

      <CampaignOverview periodKey={periodKey} />
    </Stack>
  );
}
