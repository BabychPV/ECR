import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { expect, it } from 'vitest';

/**
 * ⛔ A bare `React.lazy()` that was not loaded goes up to the boundary of the route (in the shell, of the whole application), and what was typed on
 * the page is lost. A part of a page is loaded through `lazyPart()`. Here are the only files that may use `lazy()` itself, and how many
 * times (`any`: every call there is the page of a route).
 */
const Allowed: Readonly<Record<string, readonly [calls: number | 'any', why: string]>> = {
  'app/App.tsx': [1, 'the container of notices has an answer of its own'],
  'app/AppLayout.tsx': [1, 'the page «Not found»'],
  'app/chunkReload.ts': [1, 'lazyWithReload: the parts of the shell'],
  'app/routePrefetch.ts': ['any', 'routes'],
  'app/router.tsx': ['any', 'routes'],
  'features/grid/GridFormulaBarSlot.tsx': [1, 'an empty form of its own (loadTwice)'],
  'features/grid/GridHScrollSlot.tsx': [1, 'an empty form of its own (loadTwice)'],
  'features/grid/TableNavigatorSlot.tsx': [1, 'an empty form of its own (loadTwice)'],
  'features/tableChat/TableChatBadgeSlot.tsx': [1, 'an empty form of its own (loadTwice)'],
  'pages/DocumentPage.tsx': [1, 'the page of an error, instead of the document'],
  'shared/ui/lazyPart.tsx': [1, 'lazyPart itself'],
};

const Src = path.resolve(process.cwd(), 'src');

function files(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const full = path.join(dir, name);
    if (statSync(full).isDirectory()) return name === '__tests__' || name === 'test' ? [] : files(full);

    return /\.tsx?$/.test(name) ? [full] : [];
  });
}

/** Without comments: they speak of `lazy()` a lot. */
const code = (text: string): string => text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|\s)\/\/.*$/gm, '');
const count = (text: string, what: RegExp): number => code(text).match(what)?.length ?? 0;

const BareLazy = /\blazy\s*[(<]/g;
/** A promise of a module that is kept as it is, with its failure. */
const KeptLoad = /\?\?=\s*(?:import\(|Promise\.all\(\s*\[\s*import\()/g;
/** A load in advance whose failure nobody answers for: `void loadPart();`, `() => void loadPart()}`. */
const LoudPreload = /\bvoid (?:load[A-Z]\w*\(\)|import\([^()]*\))\s*[;}]/g;

/** The files where it is found, with the number of times. */
function found(what: RegExp): Record<string, number> {
  const all = files(Src)
    .map((file) => [path.relative(Src, file).replaceAll('\\', '/'), count(readFileSync(file, 'utf8'), what)] as const)
    .filter(([, calls]) => calls > 0);
  return Object.fromEntries(all);
}

it('a part of a page is loaded through lazyPart(), not through a bare lazy(), also in a file that has one with a reason', () => {
  const calls = Object.entries(found(BareLazy)).map(([file, number]) => [file, Allowed[file]?.[0] === 'any' ? 'any' : number] as const);
  expect(Object.fromEntries(calls)).toEqual(Object.fromEntries(Object.entries(Allowed).map(([file, [number]]) => [file, number])));
});

it('a module loaded once is kept by loadOnce(): a kept failure would make every «Try again» fail', () => {
  expect(found(KeptLoad)).toEqual({});
});

it('a part is loaded in advance through preloadPart(): otherwise a lost connection is called a new version', () => {
  expect(found(LoudPreload)).toEqual({});
});

it('the guard sees a call and does not take a comment for one', () => {
  expect(count("const Part = lazy(async () => ({}));", BareLazy)).toBe(1);
  expect(count('const Part = React.lazy<Type>(load);\nconst Other = lazy(load);', BareLazy)).toBe(2);
  expect(count('/* as with lazy() */\n// lazy(x)\nconst Part = lazyPart(load);', BareLazy)).toBe(0);
  expect(count("return (loading ??= import('./a').then(keep));", KeptLoad)).toBe(1);
  expect(count("loaded ??= await import('./a');", KeptLoad)).toBe(0);
  expect(count('void loadPart();\nonPointerEnter={() => void loadPart()}', LoudPreload)).toBe(2);
  expect(count('void loadPart().catch(claimPartFailure);', LoudPreload)).toBe(0);
});
