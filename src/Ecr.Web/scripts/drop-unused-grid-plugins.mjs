/**
 * Takes the RevoGrid plugins this product never turns on out of the build.
 *
 * The library keeps them in one module with the ones every grid needs, and the grid element names each of them (`if (this.filter) … new
 * FilterPlugin(…)`), so they cannot be shaken off: a third of that module was loaded with every table and never run. Column filter, export,
 * dragging columns, automatic width and stretching are ours (`TableQueryBar`, export on the server, `columnWidths.ts`) or not offered.
 * Grouping of rows is made by every grid but listens and works only after `setGrouping`, which the library calls only for a grid with the
 * property `grouping`: the empty class stays, its work goes.
 *
 * ⛔ A plugin that is turned on after all does not go missing in silence: its constructor (of grouping: `setGrouping`) throws and names this file.
 * ⚠ The build only; `vite dev` and vitest have the whole library. A new version whose text differs stops the build.
 */
export const RevoGridPluginsModule = /[\\/]@revolist[\\/]revogrid[\\/]dist[\\/]esm[\\/]column\.drag\.plugin-[^\\/]+\.js$/;

/** Replaces a text that must be there exactly once: another version of the library stops the build. */
function replaceOnce(text, from, to) {
  if (text.split(from).length !== 2) {
    throw new Error(`RevoGrid: "${from.slice(0, 60)}" was not found as expected. Compare the new version of the library with scripts/drop-unused-grid-plugins.mjs.`);
  }

  return text.replace(from, () => to);
}

/** The plugin class -> the grid property that turns it on. */
export const UnusedGridPlugins = {
  AutoSizeColumnPlugin: 'autoSizeColumn',
  StretchColumn: 'stretch',
  ExportFilePlugin: 'exporting',
  FilterPlugin: 'filter',
  ColumnMovePlugin: 'canMoveColumns',
};

/** Made by every grid, idle until its property is set: the class -> the property and the method that starts it. */
export const IdleGridPlugins = { GroupingRowPlugin: { option: 'grouping', start: 'setGrouping' } };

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
    ...Object.fromEntries(Object.entries(IdleGridPlugins).map(([name, { option, start }]) => [name, `    ${start}() {\n        ${refusal(option)}\n    }`])),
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

  // The one question to `size` is how many columns are in the object the sorting plugin has made itself: no text, map or set comes here.
  return replaceOnce(
    result,
    `  if (isArrayLike(collection)) {
    return isString(collection) ? stringSize(collection) : collection.length;
  }
  var tag = getTag(collection);
  if (tag == mapTag || tag == setTag) {
    return collection.size;
  }
  return baseKeys(collection).length;
`,
    '  return Object.keys(collection).length;\n',
  );
}

/**
 * The library's copy of lodash. It reads "what to look for" in four forms (a function, a field name, a pair, a sample object), and the last
 * two bring in the deep comparison of any two values and the parser of paths: 3 KB gzip that every table loaded and never ran. The library
 * itself asks with a function, with one plain field name, and in one place with a sample of one field, which is a function here.
 * ⛔ Another form is refused by name, not answered wrongly.
 */
export const RevoGridHelpersModule = /[\\/]@revolist[\\/]revogrid[\\/]dist[\\/]esm[\\/]dimension\.helpers-[^\\/]+\.js$/;

/** @param {string} code The text of the helpers. @returns {string} The same module without the deep comparison. */
export function dropDeepLookup(code) {
  let result = replaceOnce(
    code,
    'findIndex(source, { prop })',
    "findIndex(source, (item) => item != null && item.prop === prop && (prop !== undefined || 'prop' in Object(item)))",
  );
  result = replaceOnce(
    result,
    `  if (typeof value == 'object') {
    return isArray$1(value)
      ? baseMatchesProperty(value[0], value[1])
      : baseMatches(value);
  }
  return property(value);
`,
    `  if (typeof value == 'string' && /^\\w+$/.test(value)) {
    return baseProperty(value);
  }
  throw new Error('RevoGrid: this way to look for an item is not in the build: scripts/drop-unused-grid-plugins.mjs');
`,
  );

  // Corrects the names of built-in types in Internet Explorer 11; the comparison and `size` were the only ones to ask for them.
  const fallback = result.indexOf('// Fallback for data views, maps, sets, and weak maps in IE 11');
  const after = result.indexOf('const getTag$1 = getTag;', fallback);
  if (fallback < 0 || after < 0) {
    throw new Error('RevoGrid: the names of types were not found as expected. Compare the new version of the library with scripts/drop-unused-grid-plugins.mjs.');
  }
  result = result.slice(0, fallback) + result.slice(after);

  // The five kinds of cache are made by the comparison and by the parser of paths only; their methods are set outside them, which keeps them in.
  const methods = /^(?:(?:ListCache|Hash|MapCache|Stack|SetCache)\.prototype\b|memoize\.Cache = ).*;\n/gm;
  if ((result.match(methods) ?? []).length !== 23) {
    throw new Error('RevoGrid: the caches were not found as expected. Compare the new version of the library with scripts/drop-unused-grid-plugins.mjs.');
  }
  result = result.replace(methods, '');

  // The parser of paths kept its answers in such a cache. The names of built-in types are asked for by calls: a bundler is told they do nothing else.
  return replaceOnce(result, 'var stringToPath = memoizeCapped(', 'var stringToPath = (').replace(
    /^(var [\w$]+ = )(getNative\()/gm,
    '$1/* @__PURE__ */ $2',
  );
}
