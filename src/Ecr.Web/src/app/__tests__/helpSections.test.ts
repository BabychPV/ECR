import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { parseMarkdown } from '@/features/help/markdown';
import { HelpRules, helpHref, helpTargetFor } from '../helpSections';
import { routes } from '../routes';

const guide = path.resolve(__dirname, '../../../../../docs/user/guide');
const langs = ['ru', 'en', 'kz'] as const;

describe('helpTargetFor — маршрут → розділ довідки', () => {
  it.each([
    ['/', false, { section: '03-dokumenty' }],
    ['/documents/42', false, { section: '04-dokument' }],
    ['/documents/42/results', false, { section: '04-dokument', anchor: 's4-21' }],
    ['/my-groups', false, { section: '06-zadachi-i-gruppy', anchor: 's6-2' }],
    ['/admin/registries', false, { section: '07-spravochniki', anchor: 's7-2' }],
    ['/admin/registries', true, { section: 'a03-redaktirovanie-spravochnikov', anchor: 'sa3-1' }],
    ['/admin/permits/types', true, { section: 'a08-detali-i-svyazi', anchor: 'sa8-7' }],
    ['/admin/security', true, { section: 'a05-bezopasnost' }],
    ['/admin/security', false, { section: 'index' }],
    ['/no/such/page', true, { section: 'index' }],
  ])('%s (адмін: %s)', (pathname, admin, target) => {
    expect(helpTargetFor(pathname, admin)).toEqual(target);
  });

  it('адреса — мова, розділ і якір', () => {
    expect(helpHref('kz', { section: '04-dokument', anchor: 's4-13' })).toBe('/help/kz/04-dokument#s4-13');
    expect(helpHref('en', { section: 'index' })).toBe('/help/en/index');
    expect(routes.help.path).toBe('/help/:lang/:section');
  });

  it('неадміна мапа ніколи не веде в адмін-розділ', () => {
    for (const rule of HelpRules) {
      expect(rule.user?.section ?? 'index').not.toMatch(/^a\d/u);
    }
  });

  it('кожен розділ і якір мапи існує в усіх трьох мовах', () => {
    const targets = HelpRules.flatMap((rule) => [rule.admin, rule.user]).filter((t) => t !== undefined);
    for (const lang of langs) {
      const files = new Set(readdirSync(path.join(guide, lang)));
      for (const target of targets) {
        expect(files, `${lang}/${target.section}.md`).toContain(`${target.section}.md`);
        if (target.anchor === undefined) continue;
        const ids = parseMarkdown(readFileSync(path.join(guide, lang, `${target.section}.md`), 'utf8')).flatMap((b) =>
          b.kind === 'heading' && b.id !== undefined ? [b.id] : [],
        );
        expect(ids, `${lang}/${target.section}.md#${target.anchor}`).toContain(target.anchor);
      }
    }
  });

  it('адмін-цілі мапи — саме розділи з `<!-- audience: admin -->`', () => {
    for (const rule of HelpRules) {
      if (rule.admin === undefined) continue;
      const head = readFileSync(path.join(guide, 'ru', `${rule.admin.section}.md`), 'utf8').split('\n')[0] ?? '';
      if (rule.admin.section.startsWith('a')) expect(head).toContain('audience: admin');
    }
  });
});
