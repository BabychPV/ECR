import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { loadCatalog } from '@/shared/i18n';
import { permissionLabel, permissionLabelKey } from '@/features/security/permissionLabel';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';

/**
 * `U-11`: 41 колонка матриці прав була підписана сирим кодом сервера.
 *
 * ⛔ Головне твердження цього файлу — НЕ «назва з'явилася». Воно про запасний
 * варіант: каталог прав приходить із сервера, і право, під яке рядка в
 * `09-seed.sql` ще немає, мусить показати САМ КОД, а не `⟦permission.…⟧`.
 * Інакше поява 42-го права псувала б екран рівно в той момент, коли на ньому
 * з'являється щось нове, — тобто «виправлення» було б гіршим за дефект.
 */

const Strings: Record<string, string> = {
  'permission.Calculation.EditConstant': 'Edit methodology constants',
  'permission.System.ManageLocalization': 'Manage interface strings and languages',
};

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

beforeEach(async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      return json(null);
    }),
  );

  await loadCatalog('en', 'private');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Назва права проти коду права (U-11)', () => {
  it('відомий код підписується рядком каталогу, а не собою', () => {
    expect(permissionLabel('Calculation.EditConstant')).toBe('Edit methodology constants');
    expect(permissionLabel('System.ManageLocalization')).toBe(
      'Manage interface strings and languages',
    );
  });

  it('НЕВІДОМИЙ код показується сам, а не позначеним ключем', () => {
    const label = permissionLabel('Future.NotSeededYet');

    // ⛔ Саме це й ламається, якщо `permissionLabel` перевести на голий `t()`:
    // на екрані з'явилося б `⟦permission.Future.NotSeededYet⟧`.
    expect(label).toBe('Future.NotSeededYet');
    expect(label).not.toContain('⟦');
    expect(label).not.toContain('permission.');
  });

  it('ключ несе код так, як його називає сервер — без приведення регістру', () => {
    // ⚠ `A7-02`: будь-яке перетворення коду на шляху до ключа дало б другу
    // відповідність, яку нема кому перевірити.
    expect(permissionLabelKey('Calculation.EditConstant')).toBe(
      'permission.Calculation.EditConstant',
    );
  });
});

/**
 * Друга половина доказу: запасний варіант не має бути ПОВСЯКДЕННИМ.
 *
 * ⛔ Тест вище робить промах каталогу нешкідливим, і саме тому потрібен цей:
 * без нього забутий у сіді рядок мовчки повертав би екран у стан `U-11` —
 * колонка знову підписана кодом, і жодна перевірка не червона.
 */
describe('Сід покриває ВЕСЬ каталог прав (U-11)', () => {
  const seed = readSeedSql();

  /** Блок `MERGE sec.Permission` — саме він є каталогом прав. */
  const start = seed.indexOf('MERGE sec.Permission');
  const end = seed.indexOf(') AS s (Code, [Group], IsDangerous)', start);
  const section = seed.slice(start, end);

  const codes = new Set(
    [...section.matchAll(/\(N'([A-Z][A-Za-z]+\.[A-Za-z]+)',\s+N'/g)].map((m) => m[1] ?? ''),
  );

  // ✎ P-1124-3: назви — лише з en-каталогу (`#UiEn`): прибрані ключі (`#UiRemoved`, `permission.Report.*` зрізів) несуть
  // ті самі імена, але назвою права вже не є.
  const named = new Set([...readSeedEnCatalog().matchAll(/N'permission\.([A-Za-z.]+)'/g)].map((m) => m[1] ?? ''));

  it('блок каталогу прав у сіді знайдено — інакше решта перевірок нічого не варта', () => {
    expect(start).toBeGreaterThan(-1);
    expect(end).toBeGreaterThan(start);
  });

  // ✎ 2026-09-29: 42-ге — `Report.ViewSnapshot` (рішення людини: вміст регуляторного зрізу).
  // ✎ 2026-10-05: 43-тє — `Document.Submit` (D-285, подання для рівня Write).
  // ✎ 2026-10-19: 45-те — `Permit.EditType`, `Permit.PublishType` (PM-04, група `Permit`).
  // ✎ 2026-10-29: 47-ме — `Document.Discuss`, `Document.DiscussModerate` (чат таблиці документа, TC).
  // ✎ 2026-10-30: 48-ме — `Document.OverrideFormula` (D-461, ручне значення замість формули).
  // ✎ 2026-11-16: 49-те — `Document.RowLock` (B75, блокування рядків; назви ru/kz/en — seed/features/B75-row-lock.sql).
  // ✎ 2026-11-18: 50-те — `Calculation.ManageSourceBinding` (B80 N1, зв'язки документа-джерела; назви ru/kz/en —
  // seed/features/B80-source-binding.sql; матриця будується з каталогу сервера, окремого клієнтського переліку немає).
  // ✎ 2026-11-19: 51-ше — `Calculation.RecalculateApprovedDependents` (B80 N5, перерахунок затверджених залежних;
  // назви ru/kz/en у сіді — перевірка «кожне право має назву» нижче).
  // ✎ 2026-11-24: −4 — прибрано `Report.BuildSnapshot`, `Report.ViewSnapshot`, `Report.Export`, `Report.EditDefinition`
  // (P-1124-3, D-NEW: зрізи звітності й конструктор звітів прибрано, звіти — у SSRS).
  // ✎ 2026-11-25: +2 — `GasComposition.View`, `GasComposition.Edit` (D-NEW, сторінка «Склад газу»; назви ru/kz/en —
  // seed/features/GAS-composition.sql). Разом 51 − 4 + 2 = 49 (зведення пачки b12).
  // ✎ 2026-11-25: 50-те — `Project.DeleteWithData` (видалення проєкту з даними; назви ru/kz/en —
  // seed/features/PURGE-project-with-data.sql).
  // ✎ 2026-11-29: 51-ше — `Registry.Delete` (архів і остаточне видалення довідника, P-1129-REGDEL; назви ru/kz/en —
  // seed/features/REG-delete.sql).
  // ✎ 2026-11-30: +2 — `Document.ViewAll`, `Document.ApproveAny` (режим власника документа, P-1129-ACCESS; назви
  // ru/kz/en — seed/features/SEC-document-owner-access.sql). Разом 53.
  // ✎ 2026-11-30: 54-те — `Document.AdministerAll` (P-1130-ADMIN-ALL, AC-44; той самий файл сіду).
  // ✎ 2026-12-01: 55-те — `Document.ActAsDeputy` (P-1201-DEPUTY; seed/features/SEC-document-deputy.sql).
  // ✎ 2026-12-03: 56-те — `Template.Import` (імпорт пакета шаблону, D-587; назви ru/kz/en —
  // seed/features/TPLPKG-template-package.sql).
  // ✎ 2026-12-04: +4 — `ReportDataset.View`, `ReportDataset.Edit`, `ReportDataset.Publish`, `ReportDataset.PreviewData`
  // (звітні набори, D-595; назви ru/kz/en — seed/features/RDS-report-datasets.sql). Разом 60.
  // ✎ 2026-12-13: 61-ше — `Calculation.ReopenSubjectPeriod` (project-window, етап 4, §7.6: повернення погодженого місяця
  // потоку; назви ru/kz/en — seed/features/CALCSUBJ-period-reopen.sql).
  // ✎ 2026-12-15: 62-ге — `Project.Unarchive` (project-window, етап 7, P8a: повернення проєкту з архіву; назви ru/kz/en —
  // seed/features/PROJECTS-unarchive.sql).
  // ✎ 2026-12-17: 63-тє — `System.ManageJobSchedules` (огляд #1307: зміна часу фонових задач і вікон викладки окремо від
  // `System.RunJob`; назви ru/kz/en — seed/features/JOBS-schedule-rights.sql).
  // ✎ 2026-12-18: −1 — `Calculation.EditConstant` прибрано (integ-ms-script-rules, людина «право прибрати»).
  it('у каталозі 62 права — рівно стільки колонок і має матриця', () => {
    expect(codes.size).toBe(62);
  });

  it('кожне право має назву в каталозі рядків', () => {
    const withoutName = [...codes].filter((code) => !named.has(code)).sort();

    expect(withoutName).toEqual([]);
  });

  it('жодна назва не заведена під право, якого немає', () => {
    const orphans = [...named].filter((code) => !codes.has(code)).sort();

    expect(orphans).toEqual([]);
  });
});
