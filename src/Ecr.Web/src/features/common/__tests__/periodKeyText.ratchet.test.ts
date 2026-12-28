import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

/**
 * The key of a period is its number in the year: 202602 is February in one project and the second quarter in another. A screen names it with the
 * kind of the project (`periodNameOf(key, kind)`, `usePeriodName`, `useProjectPeriodName`), so the bare key and a name without a kind are asked about.
 *
 * The sieve reads text: a key in a variable of another name is not seen. The server half is `PeriodNameGuardTests`.
 */

/** File (from `src/`) - how many places are right without a kind, and why. */
const Allowed: Readonly<Record<string, readonly [count: number, why: string]>> = {
  'features/calcSubjects/CalcSubjectPanel.tsx': [9, 'streams are counted by months in every project'],
  'features/calcSubjects/RejectedRowsDialog.tsx': [3, 'months of a stream'],
  'features/calcSubjects/ReopenPeriodDialog.tsx': [2, 'months of a stream'],
  'features/calcSubjects/StreamPipeline.tsx': [1, 'months of a stream'],
  'features/documents/documentPeriod.ts': [1, 'the shared way itself: no kind is known'],
  'features/grid/DocumentGrid.tsx': [2, 'columns of the months of a year sheet'],
};

const Root = path.resolve(process.cwd(), 'src');

const Site = new RegExp(
  [
    String.raw`(?<![=$])\{\s*(?:\w+\??\.)+periodKey\s*\}`,
    String.raw`\b(?:formatPeriodKey|periodNameOf)\(\s*(?:[^(),]|\([^()]*\))+\)`,
    String.raw`\b(?:label|period|month|title|text|name): String\((?:\w+\??\.)*[pP]eriodKey\)`,
    String.raw`String\((?:\w+\??\.)*[pP]eriodKey\)\.slice\(`,
  ].join('|'),
  'g',
);

/** Code without comments. */
function codeOf(text: string): string {
  return text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"`\\])\/\/.*$/gm, '$1');
}

/** A declaration `formatPeriodKey(periodKey: number)` is not a use. */
function placesOf(text: string): readonly string[] {
  return [...codeOf(text).matchAll(Site)].map((match) => match[0]).filter((place) => !/^\w+\(\s*\w+\??:/.test(place));
}

function sources(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);

    if (statSync(full).isDirectory()) return name === '__tests__' ? [] : sources(full);

    return /\.(ts|tsx)$/.test(name) && !/\.(test|spec)\.tsx?$/.test(name) && !name.endsWith('.d.ts') ? [full] : [];
  });
}

describe('a period key is not shown without the kind of its project', () => {
  it('every place is in the list, and the list has no place that is gone', () => {
    const wrong: string[] = [];
    const seen = new Set<string>();

    for (const file of sources(Root)) {
      const name = path.relative(Root, file).split(path.sep).join('/');
      const places = placesOf(readFileSync(file, 'utf8'));
      const allowed = Allowed[name]?.[0] ?? 0;

      if (places.length > 0) seen.add(name);
      if (places.length !== allowed) wrong.push(`${name}: ${String(places.length)}, allowed ${String(allowed)}: ${places.join('; ')}`);
    }
    wrong.push(...Object.keys(Allowed).filter((name) => !seen.has(name)));

    expect(wrong.join('\n')).toBe('');
  });

  it('knows the forms', () => {
    const wrong = [
      '<Table.Td>{item.periodKey}</Table.Td>',
      't("a", { period: formatPeriodKey(row.periodKey) })',
      'periodNameOf(Number(raw))',
      'const option = { label: String(item.periodKey) };',
      'const text = String(periodKey).slice(0, 4);',
    ];
    const right = [
      '<Row periodKey={item.periodKey} />',
      '`/documents/1?periodKey=${item.periodKey}`',
      'formatPeriodKey(row.periodKey, row.periodKind)',
      'const option = { value: String(item.periodKey) };',
      '// {item.periodKey}',
    ];

    expect(wrong.map((text) => placesOf(text).length)).toEqual([1, 1, 1, 1, 1]);
    expect(right.map((text) => placesOf(text).length)).toEqual([0, 0, 0, 0, 0]);
  });
});
