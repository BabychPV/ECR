import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, it } from 'vitest';
import { dropUnusedGridPlugins, IdleGridPlugins, RevoGridPluginsModule, UnusedGridPlugins } from '../../../scripts/drop-unused-grid-plugins.mjs';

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
  expect(constructor.split('\n').slice(1).map((line) => line.trim())).toEqual(['super(revogrid, providers);']);
  expect(whole.indexOf('addEventListener(')).toBeGreaterThan(whole.indexOf(`    ${start}(options) {`));

  const grid = readFileSync(path.join(dir, 'revo-grid.entry.js'), 'utf8');
  expect(grid.split(`.${start}(newVal`).length).toBe(2);
  expect(grid).toContain(`if (this.${option} && Object.keys(this.${option}).length > 0) {`);

  const text = classText(dropUnusedGridPlugins(installed), 'GroupingRowPlugin');
  expect(text.length).toBeLessThan(250);
  expect(text).toContain(`${start}() {`);
  expect(text).toContain(`RevoGrid "${option}" is not in the build: scripts/drop-unused-grid-plugins.mjs`);
});

it('resizing of rows: the library asks the plugin for every grid, and it is refused only for one with the property', () => {
  const { option, start } = IdleGridPlugins.RowResizePlugin;
  const whole = classText(installed, 'RowResizePlugin');
  // Off until the property is read, and only then it listens.
  expect(whole).toContain('this.enabled = false;');
  expect(whole).toContain(`const { plugins = [], ${option} } = this.revogrid;`);

  const text = classText(dropUnusedGridPlugins(installed), 'RowResizePlugin');
  expect(text.length).toBeLessThan(300);
  expect(text).toContain(`${start}() {\n        if (this.revogrid.${option}) throw new Error('RevoGrid "${option}" is not in the build`);
});

it('a library whose text differs stops the build', () => {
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
