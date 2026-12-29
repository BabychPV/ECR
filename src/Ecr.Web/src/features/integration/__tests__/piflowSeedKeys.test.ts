import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql, seedDir } from '@/test/seedSql';

/**
 * PI-FLOW-A (`D-597`, AC-5): кожен ключ `piflow.*`, який просять вікно «Add collection entity», вкладка Entities і
 * каталог (`piafCatalogApi.ts`), є в сіді трьома мовами з однаковими підстановками; англійський — без кирилиці.
 *
 * ⚠ Мутація: прибрати рядок `piflow.colMissingHint` (будь-якої мови) з `PIFLOW-catalog.sql` — тест червоний.
 */
const webRoot = process.cwd();
const files = [
  path.resolve(webRoot, 'src', 'features', 'integration', 'AddSourceEntityModal.tsx'),
  path.resolve(webRoot, 'src', 'features', 'integration', 'SourceEntitiesTab.tsx'),
  path.resolve(webRoot, 'src', 'features', 'integration', 'sourcesPage', 'SetupCells.tsx'),
  path.resolve(webRoot, 'src', 'features', 'integration', 'DataSourcePage.tsx'),
  path.resolve(webRoot, 'src', 'features', 'integration', 'ReclassifyEntitiesModal.tsx'),
  path.resolve(webRoot, 'src', 'features', 'mapping', 'piafCatalogApi.ts'),
  path.resolve(webRoot, 'src', 'features', 'mapping', 'PiAfCatalogPicker.tsx'),
  // PI-FLOW-B (D-600): «Показати ланцюг» і збір у графі.
  path.resolve(webRoot, 'src', 'features', 'reportDatasets', 'ColumnChainModal.tsx'),
  path.resolve(webRoot, 'src', 'features', 'dependencyGraph', 'CollectedBlock.tsx'),
  path.resolve(webRoot, 'src', 'pages', 'admin', 'ReportDatasetEditorPage.tsx'),
];

const used = new Set<string>();
for (const file of files) {
  for (const match of readFileSync(file, 'utf8').matchAll(/'(piflow(?:\.[A-Za-z0-9]+)+)'/g)) {
    used.add(match[1] as string);
  }
}

const seed = readSeedSql();

function valueOf(key: string, lang: 'en' | 'ru' | 'kz'): string | undefined {
  const escaped = key.replace(/\./g, '\\.');
  const pattern = new RegExp(`\\(N'${escaped}',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'`, 'g');
  let last: string | undefined;
  for (const match of seed.matchAll(pattern)) last = (match[1] as string).replace(/''/g, "'");

  return last;
}

const placeholders = (text: string): string => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

describe('PI-FLOW-A: ключі каталогу рядків у сіді', () => {
  it('ключі ui2 лежать у PIFLOW-ui2.sql, а не лише в каталозі', () => {
    const ui2 = readFileSync(path.join(seedDir, 'features', 'PIFLOW-ui2.sql'), 'utf8');
    for (const key of ['piflow.truncated', 'piflow.addTemplateFirst', 'piflow.reclassifyButton', 'piflow.reasonConflict']) {
      expect(used.has(key), key).toBe(true);
      expect(ui2.includes(`N'${key}'`), key).toBe(true);
    }
  });

  it('ключі ланцюга (D-600) лежать у PIFLOW-chain.sql і їх просить код', () => {
    const chain = readFileSync(path.join(seedDir, 'features', 'PIFLOW-chain.sql'), 'utf8');
    for (const key of ['piflow.chainButton', 'piflow.chainCollected', 'piflow.chainWrittenBy', 'piflow.graphCollectedItem']) {
      expect(used.has(key), key).toBe(true);
      expect(chain.includes(`N'${key}'`), key).toBe(true);
    }
  });

  it('код справді просить ключі (регулярка не порожня)', () => {
    expect(used.size).toBeGreaterThan(30);
    expect(used.has('piflow.kindTemplateAttributeHint')).toBe(true);
  });

  it.each(['en', 'ru', 'kz'] as const)('кожен ключ є мовою %s з підстановками оригіналу', (lang) => {
    const missing: string[] = [];
    const mismatched: string[] = [];

    for (const key of used) {
      const en = valueOf(key, 'en');
      const value = valueOf(key, lang);
      if (value === undefined || en === undefined) {
        missing.push(key);
        continue;
      }
      if (placeholders(value) !== placeholders(en)) mismatched.push(key);
      if (lang === 'en' && /[А-Яа-яЁёІіЇїЄєҚқҒғҮүҰұӨөҺһӘә]/.test(value)) mismatched.push(`${key} (кирилиця)`);
    }

    expect(missing, `немає ${lang}`).toEqual([]);
    expect(mismatched).toEqual([]);
  });
});
