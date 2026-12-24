/**
 * Takes the RevoGrid plugins this product never turns on out of the build.
 *
 * The library keeps them in one module with the ones every grid needs, and the grid element names each of them (`if (this.filter) … new
 * FilterPlugin(…)`), so they cannot be shaken off: a third of that module was loaded with every table and never run. Column filter, export,
 * dragging columns, automatic width and stretching are ours (`TableQueryBar`, export on the server, `columnWidths.ts`) or not offered.
 *
 * ⛔ A plugin that is turned on after all does not go missing in silence: its constructor throws and names this file.
 * ⚠ The build only; `vite dev` and vitest have the whole library. A new version whose text differs stops the build.
 */
export const RevoGridPluginsModule = /[\\/]@revolist[\\/]revogrid[\\/]dist[\\/]esm[\\/]column\.drag\.plugin-[^\\/]+\.js$/;

/** The plugin class -> the grid property that turns it on. */
export const UnusedGridPlugins = {
  AutoSizeColumnPlugin: 'autoSizeColumn',
  StretchColumn: 'stretch',
  ExportFilePlugin: 'exporting',
  FilterPlugin: 'filter',
  ColumnMovePlugin: 'canMoveColumns',
};

/** @param {string} code The module text. @returns {string} The same module with those classes emptied. */
export function dropUnusedGridPlugins(code) {
  let result = code;
  for (const [name, option] of Object.entries(UnusedGridPlugins)) {
    const start = result.indexOf(`\nclass ${name} extends BasePlugin {\n`);
    const end = start < 0 ? -1 : result.indexOf('\n}\n', start);
    if (end < 0) {
      throw new Error(`RevoGrid: class ${name} was not found as expected. Compare the new version of the library with scripts/drop-unused-grid-plugins.mjs.`);
    }

    const stub = `\nclass ${name} extends BasePlugin {\n    constructor(revogrid, providers) {\n        super(revogrid, providers);\n        throw new Error('RevoGrid "${option}" is not in the build: scripts/drop-unused-grid-plugins.mjs');\n    }`;
    result = result.slice(0, start) + stub + result.slice(end);
  }

  return result;
}
