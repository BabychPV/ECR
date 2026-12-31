import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, it } from 'vitest';
import { dropDeepLookup, dropUnusedGridPlugins, IdleGridPlugins, RevoGridHelpersModule, RevoGridPluginsModule, UnusedGridPlugins } from '../../../scripts/drop-unused-grid-plugins.mjs';

/** The build leaves out the RevoGrid plugins no grid turns on (`scripts/drop-unused-grid-plugins.mjs`). */
const root = path.resolve(import.meta.dirname, '../../..');
const dir = path.join(root, 'node_modules/@revolist/revogrid/dist/esm');
const file = readdirSync(dir)
  .map((name) => path.join(dir, name))
  .find((name) => RevoGridPluginsModule.test(name));
const installed = readFileSync(file ?? '', 'utf8');

const classText = (code: string, name: string): string => {
  const start = code.indexOf(`\nclass ${name} extends BasePlugin {`);
  return code.slice(start, code.indexOf('\n}\n', start));
};

it('the unused plugins are left as a constructor that names the property and this script', () => {
  const built = dropUnusedGridPlugins(installed);

  for (const [name, option] of Object.entries(UnusedGridPlugins)) {
    expect(classText(built, name).length).toBeLessThan(400);
    expect(classText(built, name)).toContain(`RevoGrid "${option}" is not in the build: scripts/drop-unused-grid-plugins.mjs`);
  }
});

it('the plugins every grid runs, and what the module exports, stay as they were', () => {
  const built = dropUnusedGridPlugins(installed);

  expect(classText(built, 'SortingPlugin')).toBe(classText(installed, 'SortingPlugin'));
  const exportsOf = (code: string): string => code.slice(code.indexOf('\nexport {'));
  expect(exportsOf(built)).toBe(exportsOf(installed));
});

it('grouping of rows: the library starts it only for a grid with the property, and then it is refused by name', () => {
  const { option, start } = IdleGridPlugins.GroupingRowPlugin;
  const whole = classText(installed, 'GroupingRowPlugin');
  // Nothing of it runs before `setGrouping`: the constructor only keeps what it was given, and listening starts at the end of `setGrouping`.
  const constructor = whole.slice(whole.indexOf('    constructor('), whole.indexOf('\n    }\n', whole.indexOf('    constructor(')));
  expect(constructor.split('\n').slice(1).map((line) => line.trim())).toEqual(['super(revogrid, providers);', 'this.revogrid = revogrid;', 'this.providers = providers;']);
  expect(whole.split('this.subscribe()').length).toBe(2);
  expect(whole.indexOf('this.subscribe()')).toBeGreaterThan(whole.indexOf(`    ${start}(options) {`));

  const grid = readFileSync(path.join(dir, 'revo-grid.entry.js'), 'utf8');
  expect(grid.split(`.${start}(newVal`).length).toBe(2);
  expect(grid).toContain(`if (this.${option} && Object.keys(this.${option}).length > 0) {`);

  const text = classText(dropUnusedGridPlugins(installed), 'GroupingRowPlugin');
  expect(text.length).toBeLessThan(250);
  expect(text).toContain(`${start}() {`);
  expect(text).toContain(`RevoGrid "${option}" is not in the build: scripts/drop-unused-grid-plugins.mjs`);
});

it('the lookup of the library without the deep comparison: every question it asks has the same answer, another one is refused', () => {
  const texts = readdirSync(dir).filter((name) => name.endsWith('.js')).map((name) => ({ name, text: readFileSync(path.join(dir, name), 'utf8') }));
  const helpers = texts.find(({ name }) => RevoGridHelpersModule.test(path.join(dir, name)))?.text ?? '';
  const load = (code: string): { iteratee: (value: unknown) => (item: unknown) => unknown; byProp: (store: unknown, prop: unknown) => number } =>
    new Function(`${code.replace(/^import .*$/gm, '').replace(/^export \{[^}]*\};?$/m, '').replace(/^\/\/# sourceMappingURL.*$/m, '')}
return { iteratee: baseIteratee, byProp: getSourceItemVirtualIndexByProp };`)() as ReturnType<typeof load>;
  // The two names the module takes from its neighbours are not asked for by the lookup.
  const own = 'var Symbol = globalThis.Symbol, root = globalThis, freeGlobal = globalThis, isObject = (v) => v !== null && typeof v === "object", isObjectLike = isObject, baseGetTag = (v) => Object.prototype.toString.call(v), isSymbol = (v) => typeof v === "symbol", toNumber = Number;\n';
  const before = load(own + helpers);
  const after = load(own + dropDeepLookup(helpers));

  const source = [null, { prop: 'A' }, {}, { prop: 1 }, { prop: 'B' }];
  const store = { get: (key: string) => (key === 'items' ? [4, 3, 2, 1, 0] : source) };
  for (const prop of ['A', 'B', 1, '1', undefined, 'none']) expect(after.byProp(store, prop), String(prop)).toBe(before.byProp(store, prop));
  expect(before.byProp(store, 'B')).toBe(0);
  for (const item of [{ itemIndex: 7 }, {}, null]) expect(after.iteratee('itemIndex')(item)).toBe(before.iteratee('itemIndex')(item));
  const own_ = (): number => 1;
  expect(after.iteratee(own_)).toBe(own_);
  for (const value of [{ prop: 'A' }, ['prop', 'A'], 'a.b']) expect(() => after.iteratee(value)).toThrow(/drop-unused-grid-plugins/);

  // Who else asks: a new form in a new version of the library is seen here.
  const asked = texts.flatMap(({ text }) => [...text.matchAll(/(?<![.\w$*] ?)(?:findIndex|keyBy\$1)\((?!array)([^\n]*)\)[;) ]/g)].map((found) => (found[1] ?? '').split(', ').slice(1).join(', ').slice(0, 14)));
  expect(asked.sort()).toEqual(["'itemIndex'", 'id => typeof v', '{ prop }']);
  expect(texts.flatMap(({ text }) => [...text.matchAll(/(?<![.\w$])size\((sorting|[a-z]+)\) >/g)].map((found) => found[1]))).toEqual(['sorting']);
});

/** Every place that hands a question to the lookup: the definition itself is not one. */
const lookupCalls = (texts: readonly string[]): number =>
  texts.reduce((sum, text) => sum + [...text.matchAll(/(?<!function )\bbaseIteratee(?:\$\d+)?\(/g)].length, 0);

it('nobody else in the library asks the lookup, and its callers were read in this very version', () => {
  const texts = readdirSync(dir).filter((name) => name.endsWith('.js')).map((name) => readFileSync(path.join(dir, name), 'utf8'));
  expect(lookupCalls(texts)).toBe(3);
  expect(lookupCalls([...texts, 'function other(list) { return some(list, baseIteratee$1({ prop: 1 })); }'])).toBe(4);

  // `reduce(list, { … })` goes through a call that is already counted. Every caller of `reduce`, `findIndex` and `keyBy` was read in this version;
  // with another one read them again (only a function, a plain field name or the replaced sample may be asked), then change the number.
  const installed = JSON.parse(readFileSync(path.join(dir, '..', '..', 'package.json'), 'utf8')) as { version: string };
  expect(installed.version).toBe('4.11.0');
});

it('a library whose text differs stops the build', () => {
  expect(() => dropDeepLookup('var other = 1;\n')).toThrow(/drop-unused-grid-plugins/);
  expect(() => dropUnusedGridPlugins('class Other {\n}\n')).toThrow(/drop-unused-grid-plugins/);
});

it('no grid of the product turns such a plugin on', () => {
  const sources = readdirSync(path.join(root, 'src'), { recursive: true, encoding: 'utf8' })
    .filter((name) => /\.tsx$/.test(name) && !name.includes('__tests__'))
    .map((name) => ({ name, text: readFileSync(path.join(root, 'src', name), 'utf8') }))
    .filter(({ text }) => text.includes('@revolist/react-datagrid'));
  const options = [...Object.values(UnusedGridPlugins), ...Object.values(IdleGridPlugins).map(({ option }) => option)].join('|');

  expect(sources.length).toBeGreaterThan(0);
  for (const { name, text } of sources) {
    const grids = text.split('<RevoGrid').slice(1).map((after) => after.slice(0, after.indexOf('/>')));
    expect(grids.filter((props) => new RegExp(`\\n\\s*(${options})(=|\\n)`).test(props)), name).toEqual([]);
  }
});
