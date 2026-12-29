import type { Page } from '@playwright/test';

/** Invented connections and items of the Sources page for the pictures of the guide: only reading answers are replaced, the stand is not changed. */
export type GuideLanguage = 'en' | 'ru' | 'kz';

type Row = Record<string, unknown>;
type Names = Readonly<Record<GuideLanguage, string>>;

const names = (en: string, ru: string, kz: string): Names => ({ en, ru, kz });
const ago = (hours: number): string => new Date(Date.now() - hours * 3_600_000).toISOString();

const connection = (id: number, code: string, name: Names, over: Row = {}): Row => ({
  authMode: 'Service', catalog: null, code, collectionSchedules: 0, credentialsState: 'Ok', endpoint: 'https://pi.example.invalid/piwebapi', hasSecret: false,
  id, isActive: true, maxParallel: 4, nameL10n: name, rowVersion: 'AAAAAAAAB9E=', secondaryEndpoint: null, sourceEntities: 0, transport: 'PiSqlClient', ...over,
});

const read = (hours: number, points: number, error: string | null = null): Row => ({
  errorMessage: error, finishedAt: ago(hours), pointsRetrieved: points, startedAt: ago(hours), status: error === null ? 'Succeeded' : 'Failed',
});

const calculation = (id: number, code: string): Row => ({ kind: 'Calculation', id, code, nameL10n: null, methodologyId: 9, methodologyCode: code });

const EveryHour = '0 0 * * * ?';
const DailyAtSix = '0 0 6 * * ?';

export async function serveGuideSources(page: Page, language: GuideLanguage): Promise<void> {
  const main = connection(900_001, 'PI_MAIN', names('PI System, North site', 'PI System, Северная площадка', 'PI System, Солтүстік алаң'), { collectionSchedules: 4, sourceEntities: 4 });
  const second = connection(900_002, 'PI_SECOND', names('PI System, South site', 'PI System, Южная площадка', 'PI System, Оңтүстік алаң'), { credentialsState: 'Rejected', collectionSchedules: 1, sourceEntities: 1 });
  const lab = connection(900_003, 'LAB', names('Laboratory', 'Лаборатория', 'Зертхана'), { transport: 'Sql', collectionSchedules: 1, sourceEntities: 2 });
  const archive = connection(900_004, 'ARCHIVE', names('Archive server', 'Архивный сервер', 'Мұрағат сервері'), { isActive: false });

  const item = (id: number, source: Row, name: Names, over: Row = {}): Row => ({
    code: `ITEM_${String(id)}`, dataSourceCode: source['code'], dataSourceId: source['id'], displayName: name[language], entityPath: null, gapOverDays: null, id,
    isActive: true, keyAttribute: 'Unit', kind: 'TemplateView', lastRun: read(2, 28_800), oldestGap: null, onMissingInSource: 'MarkOrphaned', registryDefId: null,
    target: null, transport: source['transport'], validFromAttribute: null, validToAttribute: null, validToInclusive: false, ...over,
  });
  const items = [
    item(900_001, main, names('Fuel gas flow', 'Расход топливного газа', 'Отын газының шығыны'), { target: calculation(1, 'STACK_BALANCE') }),
    item(900_002, main, names('Chamber temperature', 'Температура камеры', 'Камера температурасы'), {
      lastRun: read(50, 0, 'The source did not answer within 90 s.'), oldestGap: ago(50), target: calculation(2, 'CHAMBER_LIMITS'),
    }),
    item(900_003, main, names('Flare events', 'События факела', 'Алау оқиғалары'), { kind: 'EventTemplate', gapOverDays: 45, oldestGap: ago(45 * 24) }),
    item(900_004, main, names('List of units', 'Перечень установок', 'Қондырғылар тізімі'), {
      kind: 'ElementTemplate', registryDefId: 1,
      target: { kind: 'Registry', id: 1, code: 'UNITS', nameL10n: { values: names('Units', 'Установки', 'Қондырғылар') }, methodologyId: null, methodologyCode: null },
    }),
    item(900_005, second, names('Line pressure', 'Давление на линии', 'Желідегі қысым'), { lastRun: read(3, 0) }),
    item(900_006, lab, names('Composition analyses', 'Анализы состава', 'Құрам талдаулары'), { lastRun: null }),
    item(900_007, lab, names('Old analyses', 'Старые анализы', 'Ескі талдаулар'), { isActive: false }),
  ];
  const schedule = (entity: Row, cron: string): Row => ({
    cron, dataSourceCode: entity['dataSourceCode'], dataSourceId: entity['dataSourceId'], dependsOnScheduleId: null, id: entity['id'], isEnabled: true, lastError: null,
    lastErrorAt: null, lastRunAt: ago(2), lookbackDays: 7, rowVersion: 'AAAAAAAAB9E=', sourceEntityCode: entity['code'], sourceEntityId: entity['id'],
    sourceEntityName: entity['displayName'],
  });
  const schedules = items.slice(0, 6).map((entity, index) => schedule(entity, index < 3 ? EveryHour : DailyAtSix));

  await page.route(/\/api\/v1\/data-sources$/, (route) => route.fulfill({ json: [main, second, lab, archive] }));
  await page.route(/\/api\/v1\/sources$/, (route) => route.fulfill({ json: items }));
  await page.route(/\/api\/v1\/collection-schedules(\?|$)/, (route) => {
    const code = new URL(route.request().url()).searchParams.get('dataSource');

    return route.fulfill({ json: schedules.filter((entry) => code === null || entry['dataSourceCode'] === code) });
  });
}
