import type { MonacoModule } from '../expressions/monaco';

/**
 * The `ecr-script` language for Monaco (MS plan, sect. 3.2, 13).
 *
 * ⚠ Rules are described as pure data and checked by a test without Monaco
 * (`monaco.editor.tokenize` does not work in jsdom).
 */

/** Language identifier in Monaco. */
export const ScriptLanguageId = 'ecr-script';

/** Reserved words (3.2) and `table` (13.1). */
export const ScriptKeywords: readonly string[] = [
  'import', 'rows', 'from', 'where', 'active', 'when', 'const', 'var', 'visible',
  'function', 'output', 'per', 'if', 'else', 'foreach', 'substance', 'in', 'reject',
  'skip', 'true', 'false', 'null', 'row', 'period', 'header', 'key', 'entry', 'table', 'param',
];

/** Aggregates (13.1): language constructs, highlighted as built-ins. */
export const ScriptAggregates: readonly string[] = [
  'Sum', 'Min', 'Max', 'Avg', 'First', 'Count', 'Any',
];

/** Monarch token action. */
export type ScriptTokenAction =
  | string
  | { readonly token: string; readonly next?: string }
  | { readonly cases: Readonly<Record<string, string>> };

/** Rule: pattern and action. */
export type ScriptTokenRule = readonly [RegExp, ScriptTokenAction];

export interface ScriptMonarch {
  readonly defaultToken: string;
  readonly keywords: readonly string[];
  readonly aggregates: readonly string[];
  readonly tokenizer: Readonly<Record<string, readonly ScriptTokenRule[]>>;
}

/** Identifier with optional `{X}` segments (13.3). */
const Identifier = /[A-Za-z_](?:[A-Za-z0-9_]|\{[A-Za-z_][A-Za-z0-9_]*\})*/;

/** Monarch tokenizer definition. */
export function buildScriptMonarch(): ScriptMonarch {
  return {
    defaultToken: '',
    keywords: ScriptKeywords,
    aggregates: ScriptAggregates,
    tokenizer: {
      root: [
        [/\/\/.*$/, 'comment'],
        [/\/\*/, { token: 'comment', next: '@comment' }],
        [/"/, { token: 'string', next: '@doubleString' }],
        [/'/, { token: 'string', next: '@singleString' }],
        [/\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/, 'number'],
        [
          Identifier,
          { cases: { '@keywords': 'keyword', '@aggregates': 'predefined', '@default': 'identifier' } },
        ],
        [/[{}()[\]]/, '@brackets'],
        [/&&|\|\||==|!=|<=|>=|[+\-*/%<>!?:=]/, 'operator'],
        [/[;,.]/, 'delimiter'],
        [/\s+/, 'white'],
      ],
      comment: [
        [/[^*]+/, 'comment'],
        [/\*\//, { token: 'comment', next: '@pop' }],
        [/\*/, 'comment'],
      ],
      doubleString: [
        [/[^\\"]+/, 'string'],
        [/\\./, 'string.escape'],
        [/"/, { token: 'string', next: '@pop' }],
      ],
      singleString: [
        [/[^\\']+/, 'string'],
        [/\\./, 'string.escape'],
        [/'/, { token: 'string', next: '@pop' }],
      ],
    },
  };
}

/** Language configuration: brackets, auto-closing, comments. */
export function buildScriptLanguageConfiguration() {
  return {
    comments: { lineComment: '//', blockComment: ['/*', '*/'] as [string, string] },
    brackets: [
      ['{', '}'],
      ['[', ']'],
      ['(', ')'],
    ] as [string, string][],
    autoClosingPairs: [
      { open: '{', close: '}' },
      { open: '[', close: ']' },
      { open: '(', close: ')' },
      { open: '"', close: '"', notIn: ['string', 'comment'] },
      { open: "'", close: "'", notIn: ['string', 'comment'] },
    ],
    surroundingPairs: [
      { open: '{', close: '}' },
      { open: '[', close: ']' },
      { open: '(', close: ')' },
      { open: '"', close: '"' },
      { open: "'", close: "'" },
    ],
  };
}

const registered = new WeakSet<object>();

/**
 * Registers the language in Monaco. A repeated call does nothing (otherwise
 * the tokenizer and completion would be doubled).
 */
export function registerScriptLanguage(monaco: MonacoModule): string {
  if (registered.has(monaco)) return ScriptLanguageId;
  registered.add(monaco);

  monaco.languages.register({ id: ScriptLanguageId });
  monaco.languages.setLanguageConfiguration(
    ScriptLanguageId,
    buildScriptLanguageConfiguration() as unknown as Parameters<MonacoModule['languages']['setLanguageConfiguration']>[1],
  );
  monaco.languages.setMonarchTokensProvider(
    ScriptLanguageId,
    buildScriptMonarch() as unknown as Parameters<MonacoModule['languages']['setMonarchTokensProvider']>[1],
  );

  return ScriptLanguageId;
}
