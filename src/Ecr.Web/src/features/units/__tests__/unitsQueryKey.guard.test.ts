import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { queryKeys } from '@/api/queryKeys';

/**
 * Guard "the units catalog key — only from the factory" (D13).
 *
 * ⛔ Subject. The key `['units']` and its prefix forms (`['units', id, 'detail' | 'usage']`) were literals
 * in twelve files. `UnitsPage` and `UnitEditModal` invalidate the catalog by the prefix `['units']`; it is enough for
 * one screen to take another form — and after saving a unit it silently shows a stale list. `tsc`
 * does not see this: an array of strings is an array of strings.
 *
 * ⚠ What it guards. An array literal whose first element is `'units'` lives only in `api/queryKeys.ts`.
 * Comments and tests do not count (a mention in an explanation is not the place; tests read the cache deliberately).
 */
const Root = path.resolve(process.cwd(), 'src');

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);

    if (statSync(full).isDirectory()) return name === '__tests__' ? [] : sources(full);

    return /\.(ts|tsx)$/.test(name) && !/\.(test|spec)\.tsx?$/.test(name) && name !== 'schema.d.ts' ? [full] : [];
  });
}

/** Code without comments: a mention in an explanation is not the place. */
function codeOf(text: string): string {
  return text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1');
}

const UnitsLiteral = /\[\s*['"`]units['"`]\s*[,\]]/;

/** Files where a unit key is given as a literal `['units'…]` (without comments). */
export function filesWithBareUnitsKey(files: Record<string, string>): string[] {
  return Object.entries(files)
    .filter(([file, text]) => !file.endsWith(`${path.sep}queryKeys.ts`) && UnitsLiteral.test(codeOf(text)))
    .map(([file]) => file);
}

function load(): Record<string, string> {
  return Object.fromEntries(sources(Root).map((file) => [file, readFileSync(file, 'utf8')]));
}

describe('ключ кешу одиниць — єдиний опис (D13)', () => {
  it('фабрика дає префікс `units` для каталогу, подробиць і вживання', () => {
    expect([...queryKeys.units.all()]).toEqual(['units']);
    expect([...queryKeys.units.detail(7)]).toEqual(['units', 7, 'detail']);
    expect([...queryKeys.units.usage(7)]).toEqual(['units', 7, 'usage']);
  });

  it('літерал `[\'units\'…]` поза api/queryKeys.ts відсутній', () => {
    expect(filesWithBareUnitsKey(load()).map((f) => path.relative(Root, f))).toEqual([]);
  });

  it('сторож червоніє на літералі каталогу й подробиць, але не на коментарі (мутація)', () => {
    const at = (name: string): string => `${Root}${path.sep}pages${path.sep}${name}`;

    expect(filesWithBareUnitsKey({ [at('A.tsx')]: "useQuery({ queryKey: ['units'], queryFn });" })).toHaveLength(1);
    expect(
      filesWithBareUnitsKey({ [at('B.tsx')]: 'useQuery({ queryKey: ["units", id, "usage"], queryFn });' }),
    ).toHaveLength(1);
    expect(
      filesWithBareUnitsKey({ [at('C.tsx')]: "// кеш `['units']` спільний\nuseQuery({ queryKey: queryKeys.units.all() });" }),
    ).toEqual([]);
    expect(filesWithBareUnitsKey({ [at('D.tsx')]: "const x = ['unitsOfMeasure'];" })).toEqual([]);
  });
});
