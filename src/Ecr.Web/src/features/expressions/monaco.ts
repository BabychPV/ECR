import * as monaco from 'monaco-editor/editor/editor.api';

// ⛔ Contributions are wired in BY NAME, and this is not an optimisation but a decision about what
// the editor includes. Bare `editor.api` has neither hints nor autocompletion —
// the list below is the answer to "what can our expression editor do".
//
// ⚠ `editor.main` (everything at once) weighs 1,121 KB gzip versus 782 KB here: it
// also pulls in eighty-odd foreign languages — from ABAP to YAML — none of which will
// ever appear in this field.
import 'monaco-editor/editor/contrib/suggest/browser/suggestController';
import 'monaco-editor/editor/contrib/hover/browser/hoverContribution';
import 'monaco-editor/editor/contrib/bracketMatching/browser/bracketMatching';
import 'monaco-editor/editor/contrib/parameterHints/browser/parameterHints';
// Ctrl+M: Tab moves the focus instead of indenting. Without it the keyboard could not leave an editor of many lines.
import 'monaco-editor/editor/contrib/toggleTabFocusMode/browser/toggleTabFocusMode';

// ⛔ The `comment` contribution is deliberately ABSENT. With it Ctrl+/ would insert comment
// syntax that does not exist in the language (`02b` §1), and the expression would become
// unpublishable with one keystroke — with no hint as to why.
//
// ⛔ The `find` contribution is also absent: the expression is single-line, and Ctrl+F in it would intercept
// the browser page search while giving nothing in return.

import {
  expressionDark,
  expressionLight,
  monacoRules,
  type ExpressionPalette,
} from '@/shared/theme/expressionTheme';
import { buildLanguageConfiguration, buildMonarchLanguage } from './language';
import {
  functionSnippet,
  signatureOf,
  suggestionsAt,
  TriggerCharacters,
  type CompletionItem,
  type CompletionKind,
  type EditorSymbols,
} from './completion';
import { docMarkdown, hintText, hoverDoc, itemDoc } from './describe';
import { hoverAt } from './hover';
import { markersFor } from './markers';
import { t } from '@/shared/i18n';
import type { ExpressionDialect, ExpressionMetadataDto } from '@/api/types';
import { languageIdOf } from './dialect';
import EditorWorker from 'monaco-editor/editor/editor.worker?worker';

/**
 * Everything that touches Monaco. The **only** module of the app that imports it.
 *
 * ⛔ That is why — and only why — Monaco ends up in a separate chunk. A single static
 * import from any file reachable from a route would throw 782 KB gzip into the
 * shared entry chunk and break the `D-132` budget **at once for all fifteen
 * routes**, not just for this one. The entry chunk is currently 168 KB out of the allowed 250.
 *
 * ⚠ The module is loaded via `await import()` from `ExpressionEditor`, and the rest of the editor
 * code — tokenizer, completions, underlines — consists of pure modules with
 * no Monaco import: they are tested without it.
 */

/** The type returned by `await import()` of this module. */
export type MonacoModule = typeof monaco;

/** Name of the light theme in Monaco. */
export const LightTheme = 'ecr-light';

/** Name of the dark theme in Monaco. */
export const DarkTheme = 'ecr-dark';

/**
 * Source of the language composition for the providers.
 *
 * ⚠ A function, not a value: providers are registered ONCE per language, while
 * the metadata arrives from the server later and changes when the context changes.
 * Closing over a value here would mean the editor would forever offer the list
 * that existed at registration time.
 */
export type MetadataSource = () => ExpressionMetadataDto | undefined;

/**
 * Source of everything that makes up the hints of ONE editor: language composition,
 * version structure, expression table.
 *
 * ⛔ Bound to the MODEL, not to the language. Providers are registered once per
 * language, and previously they closed over the source of the FIRST editor that registered it.
 * A second editor of the same language (formula dialog after `/admin/expressions`,
 * formula of another methodology version) received hints from the first one's metadata —
 * i.e. names of a foreign version, with no hint as to the reason.
 */
export type SymbolSource = () => EditorSymbols;

let themesDefined = false;
const registered = new Set<string>();

/** Hint source of each live model — by its `uri`. */
const sources = new Map<string, SymbolSource>();

function symbolsOf(
  model: monaco.editor.ITextModel,
  dialect: ExpressionDialect,
  fallback: MetadataSource,
): EditorSymbols {
  return sources.get(model.uri.toString())?.() ?? { dialect, metadata: fallback() };
}

// ⛔ The worker is declared TOGETHER with the Monaco module, not in `index.html` and not
// globally. Without it Monaco silently replaces the worker with a stub in the main
// thread: there is no error, the editor works, and only typing in a long formula
// starts to lag — i.e. the symptom does not point to the cause at all.
//
// ⚠ It is loaded by the same `import()` as Monaco itself, so it does not end up in the route
// chunk (`D-132`).
(globalThis as { MonacoEnvironment?: monaco.Environment }).MonacoEnvironment = {
  getWorker: () => new EditorWorker(),
};

/**
 * Prepares Monaco to work with our language: themes, language, providers.
 *
 * @param dialect Dialect (`D-113`).
 * @param source Where to take the language composition from at call time.
 * @returns Language identifier for `monaco.editor.create`.
 */
export function prepare(dialect: ExpressionDialect, source: MetadataSource): string {
  defineThemes();

  const languageId = languageIdOf(dialect);

  // ⚠ Re-registering the same language would add a SECOND completion
  // provider, and every option would appear in the list twice. This becomes noticeable
  // only on the second opening of the editor — i.e. not where one
  // would look for the cause.
  if (registered.has(languageId)) {
    return languageId;
  }

  registered.add(languageId);

  monaco.languages.register({ id: languageId });

  monaco.languages.setLanguageConfiguration(
    languageId,

    // ⚠ Casting through `unknown` is unavoidable: our definitions are declared
    // `readonly` so that they cannot be edited in place, while Monaco accepts
    // mutable structures. That is a difference in modifier, not in shape.
    buildLanguageConfiguration() as unknown as monaco.languages.LanguageConfiguration,
  );

  applyGrammar(languageId, dialect, source);
  registerCompletion(languageId, dialect, source);
  registerSignatureHelp(languageId, dialect, source);
  registerHover(languageId, dialect, source);

  return languageId;
}

/**
 * Re-applies highlighting once the list of functions is known.
 *
 * ⛔ Called AFTER the server response. Until then unknown names are not marked
 * at all: red caused by an unsent request looks like an error in the text, and
 * the user starts editing what is correct.
 */
export function applyGrammar(
  languageId: string,
  dialect: ExpressionDialect,
  source: MetadataSource,
): void {
  const functionNames = source()?.functions.map((f) => f.name) ?? [];

  monaco.languages.setMonarchTokensProvider(
    languageId,
    buildMonarchLanguage({ dialect, functionNames }) as unknown as monaco.languages.IMonarchLanguage,
  );
}

/**
 * Creates the editor in the given node.
 *
 * ⛔ The settings below are not taste but a decision about what this field is NOT. An expression is
 * one line of the language, not a code file: minimap, line numbers, folding and
 * current-line highlighting would eat half the field height while
 * explaining nothing.
 */
export function create(
  host: HTMLElement,
  options: {
    value: string;
    language: string;
    theme: string;
    ariaLabel: string;
    /** Where this editor takes hints from (`SymbolSource`). */
    symbols?: SymbolSource | undefined;
    readOnly?: boolean | undefined;
  },
): monaco.editor.IStandaloneCodeEditor {
  // ⛔ The suggestion list, hover and signature help live in a node at the `body` level,
  // not inside the editor. The editor sits in modal dialogs
  // (column formula, validation rule, methodology formula), and Mantine
  // leaves a `transform` on the dialog content after the appear animation — so
  // `position: fixed` of the widgets is computed from the dialog, not the window: the list
  // appeared half a screen to the right and below the cursor (measured on the stand,
  // the offset equalled the left edge of the dialog).
  //
  // ⚠ The `monaco-editor` class on the node is mandatory: Monaco theme styles and colours
  // are bound to it, without the class the list would be colourless.
  const overflow = document.createElement('div');
  overflow.className = 'monaco-editor ecr-expression-overflow';
  overflow.style.position = 'absolute';
  overflow.style.top = '0';
  overflow.style.left = '0';
  // Above the Mantine modal dialog (200) and its popup lists (300).
  overflow.style.zIndex = '1000';
  document.body.appendChild(overflow);

  const editor = monaco.editor.create(host, {
    value: options.value,
    language: options.language,
    theme: options.theme,

    // ⛔ An accessible name is mandatory. Monaco draws its own text field with no
    // label, and no Mantine `label` covers it: without this line
    // a screen-reader user hears "text editing" and nothing more
    // (`ФВ-14.16`).
    ariaLabel: options.ariaLabel,

    minimap: { enabled: false },
    lineNumbers: 'off',
    folding: false,
    glyphMargin: false,
    lineDecorationsWidth: 0,
    lineNumbersMinChars: 0,
    renderLineHighlight: 'none',
    overviewRulerLanes: 0,
    scrollBeyondLastLine: false,
    wordWrap: 'on',
    automaticLayout: true,
    fixedOverflowWidgets: true,
    overflowWidgetsDomNode: overflow,

    // ⚠ The context menu is disabled: it holds actions that do not exist in this language —
    // "go to definition", "change all occurrences", "format".
    // Each of them promises something the editor cannot do.
    contextmenu: false,

    // ⛔ Suggestions appear ON THEIR OWN, without Ctrl+Space: both while typing a word and
    // after trigger characters (`[`, `.`, `@`, `!`). Only someone who already knows about
    // it learns about autocompletion that opens just on a key combination.
    // String literals are excluded: there one writes text, not code.
    quickSuggestions: { other: true, comments: false, strings: false },
    suggestOnTriggerCharacters: true,
    // ⚠ Words from the text itself are not suggested: in a one-line expression this is just
    // a repeat of what was typed, and next to the real names it is noise.
    wordBasedSuggestions: 'off',
    hover: { enabled: 'on', delay: 300 },
    readOnly: options.readOnly ?? false,

    scrollbar: { vertical: 'auto', horizontal: 'auto' },
  });

  editor.onDidDispose(() => overflow.remove());

  // ⛔ The Escape that closes the suggestion list must NOT close the dialog. Without
  // this Mantine received the same keystroke and closed the modal window together
  // with the unsaved formula — and now that the list opens on its own after
  // every `[`, `.` and `@`, Escape became the most frequent key in this field.
  //
  // ⚠ `data-mantine-stop-propagation` on the input field is Mantine's standard way
  // to say "this Escape is not for you". It is set IN ADVANCE, as soon as the widget
  // appears: Mantine listens to `keydown` on `window` in the capture phase, i.e.
  // earlier than any handler on the editor itself.
  const syncEscape = (): void => {
    const open = '.suggest-widget.visible, .parameter-hints-widget.visible';
    const widgetOpen = overflow.querySelector(open) !== null || host.querySelector(open) !== null;

    for (const input of host.querySelectorAll('textarea, .native-edit-context, [contenteditable]')) {
      if (widgetOpen) input.setAttribute('data-mantine-stop-propagation', 'true');
      else input.removeAttribute('data-mantine-stop-propagation');
    }
  };

  const widgets = new MutationObserver(syncEscape);
  widgets.observe(overflow, { subtree: true, childList: true, attributes: true, attributeFilter: ['class'] });
  editor.onDidDispose(() => widgets.disconnect());

  const model = editor.getModel();

  if (model !== null && options.symbols !== undefined) {
    const key = model.uri.toString();
    sources.set(key, options.symbols);
    editor.onDidDispose(() => sources.delete(key));
  }

  return editor;
}

/** Switches the model language — when the dialect was changed on the same editor. */
export function switchLanguage(
  editor: monaco.editor.IStandaloneCodeEditor,
  languageId: string,
): void {
  const model = editor.getModel();
  if (model !== null) monaco.editor.setModelLanguage(model, languageId);
}

/** Switches the editor theme. */
export function setTheme(name: string): void {
  monaco.editor.setTheme(name);
}

/** Underlines server remarks in the editor model. */
export function showDiagnostics(
  model: monaco.editor.ITextModel,
  diagnostics: Parameters<typeof markersFor>[1],
): void {
  const markers = markersFor(model.getValue(), diagnostics).map((m) => ({
    ...m,

    // ⛔ All remarks are of `Error` level. The server has no severity field
    // (`ExpressionDiagnostic`), and inventing one from the error code would mean
    // assigning some problems as "warnings" at one's own discretion — while
    // publishing rejects the version for ANY of them.
    severity: monaco.MarkerSeverity.Error,
  }));

  monaco.editor.setModelMarkers(model, 'ecr-expressions', markers);
}

function defineThemes(): void {
  if (themesDefined) return;
  themesDefined = true;

  define(LightTheme, 'vs', expressionLight);
  define(DarkTheme, 'vs-dark', expressionDark);
}

function define(name: string, base: 'vs' | 'vs-dark', palette: ExpressionPalette): void {
  monaco.editor.defineTheme(name, {
    base,
    inherit: true,
    rules: [...monacoRules(palette)],
    colors: {
      'editor.background': palette.background,
      'editor.foreground': palette.foreground,
    },
  });
}

function registerCompletion(
  languageId: string,
  dialect: ExpressionDialect,
  source: MetadataSource,
): void {
  monaco.languages.registerCompletionItemProvider(languageId, {
    // ⚠ Square bracket, dot, exclamation mark and at sign are the characters after which the
    // list must appear ON ITS OWN. Waiting for Ctrl+Space would mean that only someone who
    // already knows about it learns about autocompletion.
    triggerCharacters: [...TriggerCharacters],

    provideCompletionItems(model, position) {
      const text = model.getValue();
      const offset = model.getOffsetAt(position);
      const found = suggestionsAt(text, offset, symbolsOf(model, dialect, source));

      if (found === null) {
        return { suggestions: [] };
      }

      const { context, items } = found;
      const start = model.getPositionAt(context.replaceFrom);

      const toCursor: monaco.IRange = {
        startLineNumber: start.lineNumber,
        startColumn: start.column,
        endLineNumber: position.lineNumber,
        endColumn: position.column,
      };

      // ⚠ Auto-closing has already placed `]` after the cursor. The substitution that closes
      // the link replaces it too — otherwise it would produce `[C1]]`.
      const throughBracket: monaco.IRange =
        context.bracket?.closed === true ? { ...toCursor, endColumn: position.column + 1 } : toCursor;

      const suggestions = items.map((item) =>
        suggestion(item, item.close === true ? throughBracket : toCursor, context.typed),
      );

      return { suggestions };
    },
  });
}

/**
 * One Monaco option from our `CompletionItem`.
 *
 * ⚠ Optional fields are ADDED, not assigned `undefined`: with
 * `exactOptionalPropertyTypes` these are different things, and the second variant does not compile.
 */
function suggestion(
  item: CompletionItem,
  range: monaco.IRange,
  typed: string,
): monaco.languages.CompletionItem {
  const snippet = monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet;

  if (item.kind === 'hint' && item.hint !== undefined) {
    // ⛔ An explanation, not a substitution: choosing it inserts nothing. The filter is exactly
    // what was typed, so that Monaco does not hide the row as "not matching".
    return {
      label: hintText(item.hint),
      kind: monaco.languages.CompletionItemKind.Text,
      insertText: '',
      filterText: typed,
      sortText: '!',
      range,
    };
  }

  const insert =
    item.kind === 'function'
      ? {
          insertText: functionSnippet(item.fn ?? { name: item.insert, maxArgs: null }),
          insertTextRules: snippet,
        }
      : item.chain === true
        ? {
            insertText: `${escapeSnippet(item.insert)}].[$0]`,
            insertTextRules: snippet,
            // Next link: the list opens again, now for it.
            command: { id: 'editor.action.triggerSuggest', title: '' },
          }
        : { insertText: item.close === true ? `${item.insert}]` : item.insert };

  const documentation = itemDoc(item);

  return {
    label:
      item.description === undefined || item.description === '' || item.description === item.label
        ? item.label
        : { label: item.label, description: item.description },
    kind: kindOf(item.kind),
    range,
    ...insert,
    ...(item.sort === undefined ? {} : { sortText: item.sort }),
    ...detail(item),

    // ⛔ A plain string, not `IMarkdownString`. The description comes from the database, where
    // the administrator edits it; giving it to markup would mean
    // turning the editor hint into a place that renders foreign content.
    ...(documentation === undefined ? {} : { documentation }),
  };
}

/** Escapes text for insertion as a snippet (`$`, `}`, `\` have meaning there). */
function escapeSnippet(text: string): string {
  return text.replace(/[$}\\]/g, '\\$&');
}

function registerHover(languageId: string, dialect: ExpressionDialect, source: MetadataSource): void {
  monaco.languages.registerHoverProvider(languageId, {
    provideHover(model, position) {
      const info = hoverAt(
        model.getValue(),
        model.getOffsetAt(position),
        symbolsOf(model, dialect, source),
      );

      if (info === null) return null;

      const from = model.getPositionAt(info.from);
      const to = model.getPositionAt(info.to);

      return {
        range: {
          startLineNumber: from.lineNumber,
          startColumn: from.column,
          endLineNumber: to.lineNumber,
          endColumn: to.column,
        },
        // ⛔ Markdown here is only a frame: all text from the database is escaped
        // (`docMarkdown`), HTML is disabled, commands are untrusted.
        contents: [
          { value: docMarkdown(hoverDoc(info.symbol)), isTrusted: false, supportHtml: false },
        ],
      };
    },
  });
}

function registerSignatureHelp(
  languageId: string,
  dialect: ExpressionDialect,
  source: MetadataSource,
): void {
  monaco.languages.registerSignatureHelpProvider(languageId, {
    signatureHelpTriggerCharacters: ['(', ','],

    provideSignatureHelp(model, position) {
      const text = model.getValue();
      const name = enclosingFunction(text, model.getOffsetAt(position));

      if (name === null) return null;

      // ⛔ EXACT match first, and only then case-insensitive. In the methodology dialect
      // case is significant (`Round` exists, `ROUND` does not), and folding to a single
      // spelling would show the hint of the wrong function. The fallback pass
      // is needed for the template dialect: there names are Excel-style and case-insensitive,
      // i.e. `sum(` and `SUM(` are the same word.
      const functions = symbolsOf(model, dialect, source).metadata?.functions ?? [];
      const fn =
        functions.find((f) => f.name === name) ??
        functions.find((f) => f.name.toUpperCase() === name.toUpperCase());

      if (fn === undefined) return null;

      const documentation = itemDoc({ insert: fn.name, label: fn.name, kind: 'function', fn })
        ?.split('\n')
        .slice(1)
        .join('\n');

      return {
        value: {
          signatures: [
            {
              label: signatureOf(fn),
              parameters: [],
              ...(documentation === undefined || documentation === '' ? {} : { documentation }),
            },
          ],
          activeSignature: 0,
          activeParameter: 0,
        },
        dispose: () => {
          // The provider holds nothing: a hint is data, not a resource.
        },
      };
    },
  });
}

/**
 * Name of the function inside whose parentheses the cursor sits.
 *
 * ⚠ Counts nesting backwards from the cursor: in `SUM(ROUND(x, 2), 3)` the hint must
 * refer to `SUM` or `ROUND` depending on where exactly the cursor is, not to
 * the first name found.
 *
 * ⛔ The name is returned AS WRITTEN. There used to be `.toUpperCase()`, and for the template
 * dialect it was harmless — all 12 names there are uppercase. For the methodology
 * dialect it would mean the hint is NEVER found: in the
 * measured set all names are mixed case (`Pow`, `Round`, `if`), and
 * `POW` is not among them.
 */
function enclosingFunction(text: string, offset: number): string | null {
  let depth = 0;

  for (let i = Math.min(offset, text.length) - 1; i >= 0; i--) {
    const symbol = text[i];

    if (symbol === ')') depth++;
    else if (symbol === '(') {
      if (depth === 0) {
        return /[A-Za-z_]\w*$/.exec(text.slice(0, i))?.[0] ?? null;
      }

      depth--;
    }
  }

  return null;
}

/**
 * Right column of the substitution list.
 *
 * ⛔ A function of the `Extension` tier is marked right in the list, not in the description
 * below it: the description is seen only by someone who lingered on the option, while the decision
 * "take this function or not" is made at the moment of choosing. The marker says the same as
 * `ECR-CALC-0433`: the current engine cannot do this, so in a version with
 * `NumericMode = Legacy` such an expression will not be published.
 *
 * ⚠ The tier comes from the SERVER. A list of "our" functions hardcoded here would become
 * a second truth: a measurement (`tests/Ecr.Legacy.Probe`) would move `Ln` into the core, while the
 * editor would keep marking it as an extension.
 */
function detail(item: CompletionItem): { detail?: string } {
  const mark = item.tier === 'Extension' ? t('expressions.function.extension') : undefined;

  if (mark === undefined) {
    return item.detail === undefined ? {} : { detail: item.detail };
  }

  return { detail: item.detail === undefined ? mark : `${item.detail} · ${mark}` };
}

function kindOf(kind: CompletionKind): monaco.languages.CompletionItemKind {
  switch (kind) {
    case 'function':
      return monaco.languages.CompletionItemKind.Function;
    case 'constant':
      return monaco.languages.CompletionItemKind.Constant;
    case 'argument':
      return monaco.languages.CompletionItemKind.Variable;
    case 'formula':
      return monaco.languages.CompletionItemKind.Reference;
    case 'row':
      return monaco.languages.CompletionItemKind.EnumMember;
    case 'table':
      return monaco.languages.CompletionItemKind.Struct;
    case 'sheet':
      return monaco.languages.CompletionItemKind.Module;
    case 'keyword':
      return monaco.languages.CompletionItemKind.Keyword;
    case 'hint':
      return monaco.languages.CompletionItemKind.Text;
    default:
      return monaco.languages.CompletionItemKind.Field;
  }
}
