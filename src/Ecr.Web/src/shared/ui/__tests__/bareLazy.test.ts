import { readdirSync, readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { expect, it } from 'vitest';

/**
 * ⛔ A bare `React.lazy()` that was not loaded goes up to the boundary of the route (in the shell, of the whole application), and what was typed on
 * the page is lost. A part of a page is loaded through `lazyPart()`. Here are the only files that may use `lazy()` itself.
 */
const Allowed: Readonly<Record<string, string>> = {
  'app/App.tsx': 'the container of notices has an answer of its own',
  'app/AppLayout.tsx': 'the page «Not found»',
  'app/chunkReload.ts': 'lazyWithReload: the parts of the shell',
  'app/routePrefetch.ts': 'routes',
  'app/router.tsx': 'routes',
  'features/grid/GridFormulaBarSlot.tsx': 'an empty form of its own (loadTwice)',
  'features/grid/GridHScrollSlot.tsx': 'an empty form of its own (loadTwice)',
  'features/grid/TableNavigatorSlot.tsx': 'an empty form of its own (loadTwice)',
  'features/tableChat/TableChatBadgeSlot.tsx': 'an empty form of its own (loadTwice)',
  'pages/DocumentPage.tsx': 'the page of an error, instead of the document',
  'shared/ui/lazyPart.tsx': 'lazyPart itself',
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
const usesLazy = (text: string): boolean => /\blazy\s*[(<]/.test(text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|\s)\/\/.*$/gm, ''));

it('a part of a page is loaded through lazyPart(), not through a bare lazy()', () => {
  const found = files(Src)
    .filter((file) => usesLazy(readFileSync(file, 'utf8')))
    .map((file) => path.relative(Src, file).replaceAll('\\', '/'));
  expect(found.sort()).toEqual(Object.keys(Allowed).sort());
});

it('the guard sees a call and does not take a comment for one', () => {
  expect(usesLazy("const Part = lazy(async () => ({}));")).toBe(true);
  expect(usesLazy('const Part = React.lazy<Type>(load);')).toBe(true);
  expect(usesLazy('/* as with lazy() */\n// lazy(x)\nconst Part = lazyPart(load);')).toBe(false);
});
