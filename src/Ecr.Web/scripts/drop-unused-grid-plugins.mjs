/**
 * Takes the RevoGrid plugins this product never turns on out of the build.
 *
 * The library keeps them in one module with the ones every grid needs, and the grid element names each of them (`if (this.filter) … new
 * FilterPlugin(…)`), so they cannot be shaken off: a third of that module was loaded with every table and never run. Column filter, export,
 * dragging columns, automatic width and stretching are ours (`TableQueryBar`, export on the server, `columnWidths.ts`) or not offered.
 * Grouping of rows is made by every grid but listens and works only after `setGrouping`, which the library calls only for a grid with the
 * property `grouping`: the empty class stays, its work goes. Resizing of rows (since 4.27) is the same with the property `resizeRow`.
 *
 * ⛔ A plugin that is turned on after all does not go missing in silence: its constructor (of grouping: `setGrouping`) throws and names this file.
 * ⚠ The build only; `vite dev` and vitest have the whole library. A new version whose text differs stops the build.
 */
export const RevoGridPluginsModule = /[\\/]@revolist[\\/]revogrid[\\/]dist[\\/]esm[\\/]row-resize\.plugin-[^\\/]+\.js$/;

/** The plugin class -> the grid property that turns it on. */
export const UnusedGridPlugins = {
  AutoSizeColumnPlugin: 'autoSizeColumn',
  StretchColumn: 'stretch',
  ExportFilePlugin: 'exporting',
  FilterPlugin: 'filter',
  ColumnMovePlugin: 'canMoveColumns',
};

/** Made by every grid, idle until its property is set: the class -> the property and the method that starts it. */
export const IdleGridPlugins = {
  GroupingRowPlugin: { option: 'grouping', start: 'setGrouping' },
  // The library calls this one for every grid; the plugin starts only with the property.
  RowResizePlugin: { option: 'resizeRow', start: 'syncGridConfig', always: true },
};

/** @param {string} code The module text. @returns {string} The same module with those classes emptied. */
export function dropUnusedGridPlugins(code) {
  let result = code;
  const refusal = (option) => `throw new Error('RevoGrid "${option}" is not in the build: scripts/drop-unused-grid-plugins.mjs');`;
  const bodies = {
    ...Object.fromEntries(
      Object.entries(UnusedGridPlugins).map(([name, option]) => [
        name,
        `    constructor(revogrid, providers) {\n        super(revogrid, providers);\n        ${refusal(option)}\n    }`,
      ]),
    ),
    ...Object.fromEntries(Object.entries(IdleGridPlugins).map(([name, { option, start, always }]) => [
        name,
        `    ${start}() {\n        ${always === true ? `if (this.revogrid.${option}) ` : ''}${refusal(option)}\n    }`,
      ])),
  };
  for (const [name, body] of Object.entries(bodies)) {
    const start = result.indexOf(`\nclass ${name} extends BasePlugin {\n`);
    const end = start < 0 ? -1 : result.indexOf('\n}\n', start);
    if (end < 0) {
      throw new Error(`RevoGrid: class ${name} was not found as expected. Compare the new version of the library with scripts/drop-unused-grid-plugins.mjs.`);
    }

    const stub = `\nclass ${name} extends BasePlugin {\n${body}`;
    result = result.slice(0, start) + stub + result.slice(end);
  }

  return result;
}
