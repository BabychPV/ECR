import { describe, expect, it } from 'vitest';
import { can } from '@/shared/session/useSession';
import { childPath, navGroups, navRoutes, routeList, routes } from '@/app/routes';
import { datasetEditorPath, ReportDatasetsPath } from '@/features/reportDatasets/datasetPaths';

/**
 * Реєстр маршрутів (`PR nav-arch #1`).
 *
 * ⛔ Це та сама дисципліна, що й у `queryKeys.test.ts`: перевіряється не
 * «функція щось повертає», а інваріант, який справді захищає від регресу —
 * унікальність `path`/`id` (два записи з однаковим шляхом означали б, що
 * навбар чи `router.tsx` посилаються не туди, куди думають), і що
 * фільтрація навбару за правом дає той самий результат, що й стара логіка
 * `AppLayout.tsx` (`item.permission === undefined || can(me, item.permission)`).
 *
 * Мутаційна перевірка (RED → GREEN, вручну): дублювання шляху
 * (`adminUnits.path` тимчасово змінено на `'/admin/templates'`) валило
 * «шляхи маршрутів унікальні»; порожній рядок замість `permission` на
 * записі з правом валив «readerWithoutPermission»-перевірку нижче. Обидва
 * відновлено після підтвердження RED.
 */
describe('app/routes — реєстр маршрутів', () => {
  it('шляхи маршрутів унікальні', () => {
    const paths = routeList.map((route) => route.path);
    const unique = new Set(paths);

    expect(unique.size, 'два записи реєстру ведуть на ту саму адресу').toBe(paths.length);
  });

  it('кожен маршрут /admin/* несе право — жоден адмін-екран не рендериться без гарда', () => {
    // ⛔ Гард (`RouteGuard`) пропускає рендер наскрізь, коли `permission`
    // не задано. Глибокі адреси шаблону, версії, зв'язків, конструктора
    // довідника й версій методології жили саме так: користувач без права
    // бачив шапку сторінки й сирі 403 під нею замість сторінки відмови
    // (UX-прохід 2026-09-24). Правило тримає це для будь-якого нового
    // адмін-маршруту, а не лише для п'яти виправлених.
    const unguarded = routeList
      .filter((route) => route.path.startsWith('/admin'))
      .filter((route) => route.handle.permission === undefined)
      .map((route) => route.path);

    expect(unguarded).toEqual([]);
  });

  it('ідентифікатори записів унікальні', () => {
    const ids = routeList.map((route) => route.id);
    const unique = new Set(ids);

    expect(unique.size, 'два записи реєстру мають той самий id').toBe(ids.length);
  });

  it('childPath знімає провідний "/", а корінь дає порожній сегмент дитини', () => {
    expect(childPath(routes.adminTemplates)).toBe('admin/templates');
    expect(childPath(routes.adminTemplateVersion)).toBe(
      'admin/templates/:id/versions/:versionId',
    );
    expect(childPath(routes.home)).toBe('');
  });

  it('navRoutes — підмножина реєстру, точно ті записи, де showInNav: true', () => {
    const expectedNavIds = routeList
      .filter((route) => route.showInNav === true)
      .map((route) => route.id);

    expect(navRoutes.map((route) => route.id)).toEqual(expectedNavIds);

    // ⛔ Жоден запис поза `showInNav: true` не повинен просочитися в навбар:
    // глибокі маршрути (версія шаблону, зв'язки таблиць, конструктор
    // довідника…) не мають своєї кнопки в навбарі — лише посилання зсередини
    // відповідної сторінки.
    for (const route of navRoutes) {
      expect(route.showInNav).toBe(true);
    }
  });

  it('UI-12: кожен пункт навбару — рівно в одній групі, групи й порядок як у макеті', () => {
    const grouped = navGroups.flatMap((group) => group.routes.map((route) => route.id));

    // ⛔ Пункт поза групами зник би з меню мовчки; пункт у двох — двоївся б.
    expect([...grouped].sort()).toEqual(navRoutes.map((route) => route.id).sort());
    expect(new Set(grouped).size).toBe(grouped.length);

    // Макет `docs/design/hybrid` (`kit.js` GROUPS, `order` у `screens-*.js`); пункти, яких у
    // макеті немає (кампанія, конвеєр, сповіщення), — у кінці своєї групи.
    expect(navGroups.map((group) => [group.id, group.routes.map((route) => route.path)])).toEqual([
      // ✎ Projects (людина 08.11: «проджект перенеси в розділ work»): Documents, Projects, кампанія.
      ['work', ['/', '/projects', '/admin/campaign']],
      [
        'configure',
        [
          '/admin/templates',
          '/admin/registries',
          '/admin/permits',
          '/admin/methodologies',
          '/admin/units',
          '/admin/gas-composition',
          '/admin/dependency-graph',
          '/admin/external-calculations',
        ],
      ],
      // ✎ людина 08.12: «Data pipeline, PI data і подібне це інтерфейси»; Report datasets — власна група.
      ['interfaces', ['/admin/sources', '/admin/mapping', '/admin/pipeline', '/admin/pi-data']],
      ['reports', ['/admin/report-datasets']],
      // ✎ Projects (08.11): «Periods» і «Project settings» стали одним «Projects» у групі Work.
      // ✎ людина 25.11: «my groups перенеси в секюріті» — My groups у Access після Security.
      ['access', ['/admin/security', '/my-groups']],
      [
        'operate',
        [
          '/admin/jobs',
          '/admin/audit',
          '/admin/consistency',
          '/admin/ui-strings',
          '/admin/health',
          '/admin/notifications',
        ],
      ],
    ]);
  });

  it('UI-11: пояснення є в кожного екрана-переліку, що має його в макеті', () => {
    const described = routeList
      .filter((route) => (route.handle as { descriptionKey?: string }).descriptionKey !== undefined)
      .map((route) => route.path)
      .sort();

    expect(described).toEqual(
      [
        '/',
        '/my-groups',
        '/admin/templates',
        '/admin/registries',
        '/admin/permits',
        '/admin/permits/types',
        '/admin/permits/lists',
        '/admin/permits/groups',
        '/admin/permits/bindings',
        '/admin/permits/nae',
        '/admin/methodologies',
        '/admin/units',
        '/admin/gas-composition',
        '/admin/external-calculations',
        '/admin/sources',
        '/admin/dependency-graph',
        '/admin/mapping',
        '/admin/pi-data',
        '/admin/report-datasets',
        '/projects',
        '/admin/jobs',
        '/admin/audit',
        '/admin/consistency',
        '/admin/ui-strings',
        '/admin/health',
      ].sort(),
    );
  });

  it('ФВ-14.2: пункт навбару без permission доступний усім, пункт із permission — лише за правом (той самий фільтр, що й старий AppLayout.tsx)', () => {
    const withoutPermission = navRoutes.filter((route) => route.handle.permission === undefined);
    const withPermission = navRoutes.filter((route) => route.handle.permission !== undefined);

    // ⚠ `/` (документи) і `/my-groups` — єдині два пункти навбару БЕЗ права
    // (`H-21`): решта захищені відповідним правом. Змінити цю кількість,
    // не помітивши, означало б випадково відкрити чи закрити пункт меню.
    expect(withoutPermission.map((r) => r.id).sort()).toEqual(['home', 'my-groups'].sort());
    expect(withPermission.length).toBe(navRoutes.length - withoutPermission.length);

    const anonymous = undefined;

    for (const route of withoutPermission) {
      expect(
        route.handle.permission === undefined || can(anonymous, route.handle.permission),
      ).toBe(true);
    }

    for (const route of withPermission) {
      // Профіль без жодного права не бачить пункт, що вимагає права.
      expect(can(anonymous, route.handle.permission as string)).toBe(false);
    }
  });
});

describe('адреси звітних наборів', () => {
  // `features/reportDatasets` не імпортує реєстр маршрутів, тож тримає власні адреси — вони мусять збігатися з ним.
  it('адреси фічі збігаються з реєстром маршрутів', () => {
    expect(ReportDatasetsPath).toBe(routes.adminReportDatasets.path);
    expect(datasetEditorPath(42)).toBe(routes.adminReportDataset.path.replace(':id', '42'));
  });
});
