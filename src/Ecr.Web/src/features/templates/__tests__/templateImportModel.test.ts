import { describe, expect, it } from 'vitest';
import {
  MaxPackageBytes,
  acceptKey,
  acceptOf,
  choicesOf,
  importBlockReasons,
  ownedRegistries,
  parsePackageText,
  foreignMessageOf,
  issueText,
  localizedParams,
  reasonText,
  unmetRequirements,
} from '../templateImportModel';
import { PackageJson, planReport, readyReport } from './templateImportFixtures';

/**
 * Чиста логіка імпорту пакета шаблону: що можна відмітити, які згоди йдуть у запит, коли «Імпортувати» вимкнено і чому.
 * Мутаційний доказ: у `choicesOf` показувати прапорець і для залежності під власником — червоніє перший тест.
 */
describe('templateImportModel', () => {
  it('прапорці є лише у відсутніх і доповнюваних залежностей; тотожні й під власником — без прапорця', () => {
    const choices = choicesOf(planReport());

    expect(choices.map((c) => `${c.key}/${c.action}`)).toEqual([
      'registry:STATUSES/create',
      'registry:EXISTING/extend',
      'permitType:PT1/create',
    ]);
  });

  it('згоди у запиті — лише з відмічених; нічого не відмічено наперед', () => {
    const choices = choicesOf(planReport());

    expect(acceptOf(choices, new Set())).toEqual({
      createRegistries: [],
      extendRegistries: [],
      createPermitTypes: [],
      extendPermitTypes: [],
    });
    expect(acceptOf(choices, new Set(['registry:STATUSES', 'registry:EXISTING', 'permitType:PT1']))).toEqual({
      createRegistries: ['STATUSES'],
      extendRegistries: ['EXISTING'],
      createPermitTypes: ['PT1'],
      extendPermitTypes: [],
    });
  });

  it('ключ згод не залежить від порядку відміток', () => {
    const a = acceptKey({ createRegistries: ['B', 'A'], extendRegistries: null, createPermitTypes: [], extendPermitTypes: null });
    const b = acceptKey({ createRegistries: ['A', 'B'], extendRegistries: [], createPermitTypes: null, extendPermitTypes: [] });

    expect(a).toBe(b);
  });

  it('невідмічене потрібне шаблону — незадоволена вимога з колонками; відмічене — ні', () => {
    const choices = choicesOf(planReport());

    const none = unmetRequirements(choices, new Set());
    expect(none.map((u) => u.choice.code)).toEqual(['STATUSES', 'EXISTING']);
    expect(none[0]?.requiredBy).toEqual(['column S1/T1/STATUS']);
    expect(none[1]?.requiredAdditions).toEqual(['entry:NEW']);

    expect(unmetRequirements(choices, new Set(['registry:STATUSES', 'registry:EXISTING']))).toEqual([]);
  });

  it('«Імпортувати» вимкнено: без звіту, для чужого вибору, при незадоволених вимогах, блокерах, нестачі прав, тотожній чернетці', () => {
    const report = planReport();
    const choices = choicesOf(report);
    const all = new Set(['registry:STATUSES', 'registry:EXISTING']);
    const reasonsOf = (args: Partial<Parameters<typeof importBlockReasons>[0]>): string[] =>
      importBlockReasons({ report, reportKey: 'k', currentKey: 'k', pending: false, choices, selected: all, ...args }).map((r) => r.kind);

    expect(reasonsOf({ report: null })).toContain('checking');
    expect(reasonsOf({ reportKey: 'other' })).toContain('checking');
    expect(reasonsOf({ pending: true })).toContain('checking');
    expect(reasonsOf({ selected: new Set() })).toContain('unmet');

    // Блокер сервера без незадоволених вимог — все одно блокує; за наявних вимог не дублюється.
    expect(reasonsOf({})).toEqual(['blockers']);
    expect(reasonsOf({ selected: new Set() })).toEqual(['unmet']);

    expect(reasonsOf({ report: readyReport() })).toEqual([]);
    expect(reasonsOf({ report: readyReport({ outcome: 'unchanged' }) })).toEqual(['unchanged']);
    expect(reasonsOf({ report: readyReport({ missingPermissions: ['Registry.EditData'] }) })).toEqual(['missingPermissions']);
  });

  it('довідники під власником групуються за ключем власника', () => {
    const owned = ownedRegistries(planReport());

    expect([...owned.keys()]).toEqual(['permitType:PT1']);
    expect(owned.get('permitType:PT1')?.map((r) => r.code)).toEqual(['PRM_PT1']);
  });

  it('файл: більше 32 МБ, не JSON, не пакет — окремі причини; пакет приймається', () => {
    expect(parsePackageText('{}', MaxPackageBytes + 1)).toEqual({ ok: false, reason: 'tooLarge' });
    expect(parsePackageText('{ це не JSON', 10)).toEqual({ ok: false, reason: 'notJson' });
    expect(parsePackageText('[]', 2)).toEqual({ ok: false, reason: 'notPackage' });
    expect(parsePackageText('{"format":"other"}', 18)).toEqual({ ok: false, reason: 'notPackage' });
    expect(parsePackageText(PackageJson, PackageJson.length).ok).toBe(true);
  });

  it('зауваження й причина відмальовуються з каталогу за ключем сервера з параметрами, а не з українського detail', () => {
    const issue = planReport().blockers[0]!;

    // Каталог у тесті порожній: `t()` показує ключ і параметри — отже, текст береться з ключа, не з `detail`.
    expect(issueText(issue)).toContain('templatePackage.msg.dependencyNotAccepted');
    expect(issueText(issue)).toContain('code=STATUSES');
    expect(issueText(issue)).not.toContain('Без згоди');
    // Службовий токен виду залежності підміняється словом з каталогу.
    expect(localizedParams({ kind: 'registry', code: 'X' })['kind']).toContain('templatePackage.kindNoun.registry');
    expect(localizedParams({ where: 'table:TBL' })['where']).toContain('templatePackage.where.table');
    expect(localizedParams({ items: 'rule:R9 (inactive), field:F' })['items']).toContain('templatePackage.itemInactive');

    const reason = planReport().permitGroups[0]!.reasons![0]!;
    expect(reasonText(reason)).toContain('templatePackage.reasonMsg.permitGroupMemberUnknown');
    expect(foreignMessageOf(reason)).toBeNull();
    expect(foreignMessageOf(planReport().permitGroups[0]!.reasons![1]!)).toBe('validator text');
  });

  it('без ключа (старий сервер) лишається запасний detail', () => {
    expect(issueText({ kind: 'x', location: '', detail: 'запасний' })).toBe('запасний');
  });
});
