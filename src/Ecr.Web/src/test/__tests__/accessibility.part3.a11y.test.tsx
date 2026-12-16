import { describe as suite, it, expect } from 'vitest';
import { render } from '@testing-library/react';
import type { JSX } from 'react';
import { describe as report, findViolations } from '@/test/a11y';
import { describeHits, findKeyLikeText } from '@/test/keyLikeText';
import { loadCatalog } from '@/shared/i18n';
import {
  Shell,
  Themes,
  createScanClient,
  registerA11yFetchMock,
  settleQueries,
} from '@/test/__tests__/a11yFixtures';
import { SecurityPage } from '@/pages/admin/SecurityPage';
import { PeriodsPage } from '@/pages/admin/PeriodsPage';
import { ProjectSettingsPage } from '@/pages/admin/ProjectSettingsPage';
import { ProjectLifecycleTab } from '@/pages/projects/ProjectLifecycleTab';
import { ProjectsPage } from '@/pages/projects/ProjectsPage';
import { SourcesPage } from '@/pages/admin/SourcesPage';
import { MappingPreviewPage } from '@/pages/admin/MappingPreviewPage';
import { PiDataPage } from '@/pages/admin/PiDataPage';
import { PipelinePage } from '@/pages/admin/PipelinePage';
import { JobsPage } from '@/pages/admin/JobsPage';
import { NotificationsPage } from '@/pages/admin/NotificationsPage';
import { CampaignOverviewPage } from '@/pages/admin/CampaignOverviewPage';
import { ExternalCalculationsPage } from '@/pages/admin/ExternalCalculationsPage';

/**
 * WCAG 2.1 AA на кожному маршруті (`ФВ-14.16`, `D-127`) — частина 3 із 4
 * (`Q-270`). Контекст і причина розбиття — див. `part1` цього ж набору.
 *
 * У цій частині немає жодного з трьох найповільніших маршрутів заміру
 * 2026-09-07 (вони розподілені по `part1`, `part2` і `part4`) — тому вона
 * очікувано найлегша з чотирьох; це не проблема балансування, а те, що
 * важких маршрутів усього три на 24.
 */
const Pages: [string, () => JSX.Element][] = [
  ['/admin/security', SecurityPage],
  // ✎ Projects (макет 08.11): перелік і три вкладки проєкту замість «Periods» і «Project settings».
  ['/projects', ProjectsPage],
  ['/projects/1/periods', () => <PeriodsPage projectId={1} />],
  // ✎ 24.11: колишня Settings — вкладки Templates (одна таблиця шаблонів з погодженням) і General.
  ['/projects/1/templates', () => <ProjectSettingsPage projectId={1} view="templates" />],
  ['/projects/1/lifecycle', () => <ProjectLifecycleTab projectId={1} />],
  ['/projects/1/general', () => <ProjectSettingsPage projectId={1} view="general" />],
  ['/admin/sources', SourcesPage],
  ['/admin/mapping', MappingPreviewPage],

  // ⚠ Редактор конвеєра (`ФВ-14.3`, область 9) — сюди ж: частина найлегша.
  ['/admin/pipeline', PipelinePage],
  ['/admin/jobs', JobsPage],

  // ⚠ Новий маршрут (`BE-33`) додано саме сюди: ця частина найлегша, і жодного
  // з трьох найповільніших маршрутів у ній немає.
  ['/admin/notifications', NotificationsPage],

  // ⚠ Огляд кампанії (`BE-22`) — теж сюди, з тієї самої причини. Фікстура неоднорідна
  // (`a11yFixtures.tsx`, `CampaignDocumentsFixture`, ✎ campaign-attention): axe сканує вердикт, чипи,
  // смугу потоку, секції, «No access» і «Load more».
  ['/admin/campaign', CampaignOverviewPage],

  // ⚠ «Дані з PI» (`D-463`) — сюди ж, з тієї самої причини (найлегша частина).
  ['/admin/pi-data', PiDataPage],

  // ✎ integ-calc-pi-4: «Зовнішні розрахунки» — перелік потоків; шторка й вкладки — у власному `ExternalCalculations.a11y.test.tsx`.
  ['/admin/external-calculations', ExternalCalculationsPage],
];

registerA11yFetchMock();

suite.each(Themes)('Доступність маршрутів (%s)', (colorScheme) => {
  it.each(Pages)('ФВ-14.16: %s не має порушень critical і serious', async (_path, Page) => {
    const client = createScanClient();
    const { container } = render(
      <Shell colorScheme={colorScheme} client={client}>
        <Page />
      </Shell>,
    );

    // ⚠ Той самий сліпий кут, що й у ФВ-14.9: без очікування axe бачив лише
    // те, що малюється до першої відповіді (див. `settleQueries`).
    await settleQueries(client);

    const violations = await findViolations(container);

    expect(violations, report(violations)).toHaveLength(0);
  });
});

suite('Технічні ключі на екрані', () => {
  it.each(Pages)('ФВ-14.9: %s показує людський текст, а не ключі', async (_path, Page) => {
    await loadCatalog('en', 'public');
    await loadCatalog('en', 'private');

    const client = createScanClient();
    const { container } = render(
      <Shell colorScheme="light" client={client}>
        <Page />
      </Shell>,
    );

    // ⚠ Див. `settleQueries`: без очікування сторож бачив лише те, що
    // малюється до першої відповіді. Неактивні вкладки з `keepMounted={false}`
    // не рендеряться й так — їхній вміст сторож не бачить за визначенням.
    await settleQueries(client);

    const hits = findKeyLikeText(container);

    expect(hits, describeHits(hits)).toHaveLength(0);
  });
});
