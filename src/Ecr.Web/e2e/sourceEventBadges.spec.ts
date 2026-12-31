import { expect, test, type Locator } from '@playwright/test';
import { Empty, user, whole } from './badges';
import { serveWorld } from './gridWorld';

/**
 * F360, F368: the states and the comparison in both event lists of a source are read whole and without scrolling sideways at 1366 and 1600 in
 * English, Russian and Kazakh. F367: so are the buttons of the filter by state.
 * Made-up answers of the server in the browser (`gridWorld.ts`), no stand is needed.
 */
const Hour = 3_600_000;
const ago = (hours: number): string => new Date(Date.now() - hours * Hour).toISOString();
const Statuses = ['Synced', 'Open', 'Missing', 'PeriodClosed', 'PeriodChanged', 'PeriodNotOpen', 'Unmapped', 'RowLimit'];
const EntityId = 900_001;

type Row = Record<string, unknown>;

const Connection: Row = {
  authMode: 'Service', catalog: null, code: 'E2E_EVENTS', collectionSchedules: 0, credentialsState: 'Ok', endpoint: 'https://pi.example.invalid',
  hasSecret: false, id: 900_001, isActive: true, maxParallel: 4, nameL10n: { en: 'Demonstration PI', ru: 'Demonstration PI', kz: 'Demonstration PI' },
  rowVersion: 'AAAAAAAAB9E=', secondaryEndpoint: null, sourceEntities: 1, transport: 'PiSqlClient',
};
const Entity: Row = {
  code: 'Demonstration_Event_Template', dataSourceCode: 'E2E_EVENTS', dataSourceId: 900_001, displayName: 'Demonstration events', entityPath: null,
  gapOverDays: null, id: EntityId, isActive: true, keyAttribute: null, kind: 'EventTemplate', lastRun: null, oldestGap: null,
  onMissingInSource: 'MarkOrphaned', readElsewhereAt: ago(1), registryDefId: null, target: null, transport: 'PiSqlClient',
  validFromAttribute: null, validToAttribute: null, validToInclusive: false,
};
const event = (status: string, index: number): Row => ({
  endLocal: ago(index + 1), endUtc: ago(index + 1), eventName: `Demonstration event of the unit number ${String(index)}`,
  primaryElement: `Demonstration_Unit_${String(index)}`, startLocal: ago(index + 2), startUtc: ago(index + 2), status, timeZoneId: 'Asia/Almaty',
});
const PiEvents = Statuses.map((status, index) => ({
  ...event(status, index),
  // One attribute that differs and one that matches: the longest text of the last column.
  attributes: ['Match', 'Differs'].map((comparison, n) => ({
    attribute: `Attribute_${String(n)}`, cellOrigin: null, cellValue: '1', columnCode: `C${String(n)}`, columnDefId: n + 1, comparison,
    expectedValue: '2', piChangedAt: ago(3), piUnit: null, piValueNumeric: '2', piValueText: null, piValueTruncated: false, reason: null, scope: 'Event',
  })),
  eventId: `00000000-0000-0000-0000-00000000000${String(index)}`, firstSeenAt: ago(9), lastSeenAt: ago(1), lastSyncAt: ago(1), linkId: index + 1,
  mapId: 1, periodKey: 202_612, reason: null, rowHidden: false,
  // The first one has a row in a document, the others have none.
  row: index === 0 ? { documentId: 1, documentKey: 'DEMO-2026-0001', periodKey: 202_612, periodKind: 'Month', rowKey: 'EF-0' } : null, sourceModifiedUtc: ago(2),
}));
const ConnectionEvents = Statuses.map((status, index) => ({
  ...event(status, index), documentId: 1, documentKey: 'DEMO-2026-0001', id: index + 1, keptManual: ['VOLUME_OF_THE_EVENT'], mapId: 1,
  periodKey: 202_612, periodKind: 'Month', rowKey: `EF-${String(index)}`, sourceEventId: `event-${String(index)}`, unmapped: [],
}));

/** These are seen without scrolling sideways. */
async function inWindow(badges: Locator, where: string): Promise<void> {
  const outside = await badges.evaluateAll((elements) =>
    elements
      .filter((element) => {
        const { right } = element.getBoundingClientRect();
        let edge = window.innerWidth;
        for (let box = element.parentElement; box !== null; box = box.parentElement) {
          if (getComputedStyle(box).overflowX !== 'visible') edge = Math.min(edge, box.getBoundingClientRect().right);
        }

        return right > edge + 1;
      })
      .map((element) => element.textContent ?? ''),
  );
  expect.soft(outside, `${where}: behind the edge`).toEqual([]);
}

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`sourceEventBadges: states in the event lists of a source, ${language}`, async ({ page }, info) => {
    test.setTimeout(240_000);
    await serveWorld(page, Empty, language, (at) => {
      if (at === '/me') return user(language);
      if (at === '/data-sources') return [Connection];
      if (at === '/sources') return [Entity];
      if (/^\/sources\/\d+\/source-events$/.test(at)) return { items: ConnectionEvents, nextCursor: null, totalCount: ConnectionEvents.length };
      if (at.endsWith('/raw-data/events')) return { items: PiEvents, nextCursor: null, totalCount: PiEvents.length };
      if (at.endsWith('/raw-data/events/removed')) return { items: [], isTruncated: false };
      if (at.endsWith('/raw-data/events/maps')) {
        return {
          code: Entity['code'], displayName: Entity['displayName'], periods: [], sourceEntityId: EntityId,
          maps: [{ documentId: 1, documentKey: 'DEMO-2026-0001', documentVisible: true, fields: [], hasMonthColumnFields: false, isActive: true, mapId: 1, tableCode: 'EVENTS' }],
        };
      }

      return undefined;
    });
    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
      for (const [place, address, state, others] of [
        ['item', `/admin/sources?entity=${String(EntityId)}`, '[data-pi-event-status]', '[data-pi-event-differs]'],
        ['connection', '/admin/sources?panel=E2E_EVENTS&tab=events', '[data-event-status]', '[data-event-kept-manual] .mantine-Badge-root'],
      ] as const) {
        const where = `${language} ${String(width)} ${place}`;
        await page.goto(address);
        await expect(page.locator(state), where).toHaveCount(Statuses.length, { timeout: 100_000 });
        await page.locator(state).first().scrollIntoViewIfNeeded();
        await page.screenshot({ path: info.outputPath(`${place}-${String(width)}.png`) });
        await whole(page.locator(`${state}, ${others}`), where);
        await inWindow(page.locator(`${state}, ${others}`), where);
        if (place === 'connection') {
          const chips = page.locator('[data-source-events-filter-status-option]');
          await expect(chips, where).toHaveCount(Statuses.length);
          await inWindow(chips, `${where}, filter`);
          await page.locator('[data-source-events-filters]').screenshot({ path: info.outputPath(`filter-${String(width)}.png`) });
          // More than one line of them doesn't lie on the filters below.
          const apart = await page.locator('[data-source-events-filter-status]').evaluate((element) => {
            const own = Math.max(...[...element.querySelectorAll('button')].map((button) => button.getBoundingClientRect().bottom));

            return own <= element.getBoundingClientRect().bottom + 1;
          });
          expect.soft(apart, `${where}: the filter holds its buttons`).toBe(true);
        }
      }
    }
  });
}
