import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, it } from 'vitest';
import { dropUnusedGridPlugins, RevoGridPluginsModule, UnusedGridPlugins } from '../../../scripts/drop-unused-grid-plugins.mjs';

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

  for (const name of ['SortingPlugin', 'GroupingRowPlugin']) expect(classText(built, name)).toBe(classText(installed, name));
  const exportsOf = (code: string): string => code.slice(code.indexOf('\nexport {'));
  expect(exportsOf(built)).toBe(exportsOf(installed));
});

it('a library whose text differs stops the build', () => {
  expect(() => dropUnusedGridPlugins('class Other {\n}\n')).toThrow(/drop-unused-grid-plugins/);
});

it('no grid of the product turns such a plugin on', () => {
  const sources = readdirSync(path.join(root, 'src'), { recursive: true, encoding: 'utf8' })
    .filter((name) => /\.tsx$/.test(name) && !name.includes('__tests__'))
    .map((name) => ({ name, text: readFileSync(path.join(root, 'src', name), 'utf8') }))
    .filter(({ text }) => text.includes('@revolist/react-datagrid'));
  const options = Object.values(UnusedGridPlugins).join('|');

  expect(sources.length).toBeGreaterThan(0);
  for (const { name, text } of sources) {
    const grids = text.split('<RevoGrid').slice(1).map((after) => after.slice(0, after.indexOf('/>')));
    expect(grids.filter((props) => new RegExp(`\\n\\s*(${options})(=|\\n)`).test(props)), name).toEqual([]);
  }
});
