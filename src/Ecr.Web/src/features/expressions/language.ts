import type { ExpressionDialect } from './dialect';
import { allowsMethodologyRefs } from './dialect';

/**
 * Expression language highlighting (`02b`) for Monaco.
 *
 * ⛔ **This is colouring, not validation.** The Monarch tokenizer is a second,
 * approximate implementation of the lexicon. Letting it judge whether an expression is correct
 * would create a second truth about the language: the editor would light up green what
 * publication rejects, and red what it accepts. Correctness is decided by the
 * SERVER — with the same checks it uses to reject publication (`02b` §12).
 *
 * ⚠ The boundary is drawn like this: only the token's **lexical class** is decided here.
 * `invalid` is assigned exclusively to characters that do not exist in the language **at all** —
 * never to a construct that is merely forbidden in this dialect or does not resolve.
 * So `@Arg` in a template formula is an ordinary variable here: whether it is forbidden or not
 * is up to the server, and it also explains why (`Parser.cs`: «належить діалекту
 * методологій» — "belongs to the methodology dialect").
 */

/** Keywords of both dialects (`02b` §1). */
const Keywords = ['AND', 'OR', 'NOT', 'WHERE'] as const;

/** Constant literals of the language (`02b` §1). */
const Literals = ['TRUE', 'FALSE', 'NULL'] as const;

/** Language construction parameters. */
interface LanguageOptions {
  /** Dialect — determines how `!` is parsed (`D-113`). */
  readonly dialect: ExpressionDialect;

  /**
   * Dialect function names — **from the server** (`FunctionRegistry.Names`).
   *
   * ⛔ The list of 12 and 24 names (`02b` §7–§8) is not hard-coded here. A hard-coded list would mean a
   * second truth about the composition of the language: a function added on the server — the editor would stop
   * highlighting it, and it would look like an error in the text.
   *
   * ⚠ An empty list means "not loaded yet", NOT "there are no functions". While
   * it is empty, no name is marked: absence of knowledge must not
   * look like knowledge of absence.
   */
  readonly functionNames: readonly string[];
}

/**
 * Builds the Monarch definition for a dialect.
 *
 * Returns a structure rather than registering it: registration needs Monaco, which
 * weighs hundreds of kilobytes and is loaded as a separate chunk (`D-132`). A pure function
 * is verified without it.
 *
 * @param options The dialect and the list of functions received from the server.
 */
export function buildMonarchLanguage(options: LanguageOptions): MonarchLanguage {
  // ⚠ Upper case: `ignoreCase: true` reduces both sides of `cases` to
  // one spelling, so the list must be in one case for the matching
  // to work at all.
  //
  // ⚠ In the methodology dialect the case of a name is SIGNIFICANT (`Pow` exists, `POW` does not), and
  // this difference is not reproduced here: `POW(2,3)` will be coloured as a known
  // function. This is a deliberate boundary of the file, not an oversight — only the
  // LEXICAL CLASS of the token is decided here, while correctness is decided by the server, in words
  // ("the case is significant, and it is written 'Pow'", in the server's Ukrainian wording). Splitting case in Monarch
  // would mean introducing a second list of keywords (`and`/`AND`, `true`/`TRUE`),
  // i.e. one more truth about the language — exactly what this file is written against.
  const functions = options.functionNames.map((name) => name.toUpperCase());

  // ⛔ The formula reference `!Name` exists only in the methodology dialect, and only
  // when the name is NOT followed by a parenthesis: `!SUM(x)` is the negation of a call, not a
  // formula named "SUM". The rule repeats `Parser.State.IsFormulaRef` verbatim
  // — the only real ambiguity of the grammar. Diverging from it would mean
  // colouring a negation as a reference in exactly those expressions where the difference
  // changes the result.
  //
  // ⚠ The word boundary before the lookahead is NOT decorative. Without it the pattern
  // backtracks: on `!SUM(x)` it shortens the name to `SU`, and then "the next
  // character is not a parenthesis" becomes true — the negation would be coloured as a reference to a
  // formula named `SU`. The editor would show a different meaning than the parser sees, and exactly where
  // the difference changes the result.
  const formulaRef: readonly TokenRule[] = allowsMethodologyRefs(options.dialect)
    ? [[/![A-Za-z_]\w*\b(?!\s*\()/, 'tag']]
    : [];

  return {
    ignoreCase: true,
    keywords: [...Keywords],
    literals: [...Literals],
    functions,

    // ⛔ There is deliberately NO comment rule: comments do not exist in the language
    // (`02b` §1 — explanations live in the formula description field). So `--` in the text
    // shows as two minuses, which is what it is.
    brackets: [
      { open: '(', close: ')', token: 'delimiter.parenthesis' },
      { open: '[', close: ']', token: 'delimiter.square' },
    ],

    tokenizer: {
      root: [
        [/[ \t\r\n]+/, 'white'],

        // ── Methodology references (`02b` §3.4) ─────────────────────────────
        // A prefix without a name is highlighted too: the user types character by character,
        // and it is at "CST." that they expect the list of substitutions.
        [/CST\.[A-Za-z_]\w*/, 'constant'],
        [/CST\./, 'constant'],
        // ⛔ Dots are PART of the name (`I.6`, `02b` §3.4). Without the tail
        // `@GCV.HSE400_FG_Makat_Methane` would be coloured as `@GCV` plus something
        // else, and the editor would show a different meaning than the parser sees: there
        // it is ONE reference to an argument. The corpus has 2534 such names.
        //
        // ⚠ A dot continues the name only before a letter or underscore —
        // verbatim as `Lexer.ReadDottedName`. Otherwise `@X.5` would be coloured
        // to the end of the number, while the lexer stops at the dot.
        [/@[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*/, 'variable'],

        // ⚠ `!=` goes BEFORE the formula reference, otherwise `a != b` would be read
        // as "a" and the reference "= b", and the inequality would vanish from the language.
        [/!=/, 'operator'],
        ...formulaRef,

        // ── Document header: in BOTH dialects (`02b` §3.3 item 4, §3.4) ───────
        [/HDR\.[A-Za-z_]\w*/, 'attribute.name'],
        [/HDR\./, 'attribute.name'],

        // ── Literals ───────────────────────────────────────────────────────
        [/'/, { token: 'string.quote', next: '@string' }],
        [/\d+\.\d+/, 'number.float'],
        [/\d+/, 'number'],

        [/\[/, { token: 'delimiter.square', next: '@reference' }],

        // ── Function call ─────────────────────────────────────────────────
        // ⚠ An unknown name remains an ORDINARY identifier, not an error.
        // The absence of highlighting is itself the signal "I do not know such a function"; that
        // it is an error will be said by the server — and it will say which one exactly. This matters: the current
        // template has 429 `VLOOKUP` calls, and each must explain itself in text, not
        // by red colour alone.
        [
          /[A-Za-z_]\w*(?=\s*\()/,
          { cases: { '@functions': 'predefined', '@default': 'identifier' } },
        ],

        [
          /[A-Za-z_]\w*/,
          {
            cases: {
              '@keywords': 'keyword',
              '@literals': 'constant.language',
              '@default': 'identifier',
            },
          },
        ],

        [/[()]/, '@brackets'],
        [/,/, 'delimiter'],
        // ✎ lane/integ-methodology-ui: the dot between links is a language lexeme (`TokenType.Dot`:
        // `[Period].Days`, `[Sheet].[Row]`), so `invalid` does not apply to it (see the file boundary above).
        // Without this rule the calendar context from the syntax help was coloured as an error.
        [/\./, 'delimiter'],
        [/(<=|>=|<>|==|&&|\|\||[-+*/%^&<>=?:!])/, 'operator'],
        [/./, 'invalid'],
      ],

      // ── Inside "[...]": references ─────────────────────────────────────
      // Sheet code, row key, range and period shift (`02b` §3–§4).
      reference: [
        [/[ \t\r\n]+/, 'white'],

        // Period shift: "Period", "Period:-1", "Period:+1"; absolute year period "Period:#3" (`02b` §3.2).
        [/(Period)(\s*:\s*)([+-]?\d+|#\d+)/, ['keyword', 'delimiter', 'number']],
        [/Period\b/, 'keyword'],

        // Substitution of the current column (`02b` §1, `column_selector`).
        [/\{(Month|Period)\}/, 'variable.predefined'],

        // ⛔ `switchTo`, not `next`: the predicate REPLACES the reference state, it is not
        // nested within it. Otherwise its "]" would return us to the reference
        // instead of the expression, and the rest of the formula would be coloured by the rules of
        // square brackets.
        [/WHERE\b/, { token: 'keyword', switchTo: '@predicate' }],

        [/\]/, { token: 'delimiter.square', next: '@pop' }],
        [/:/, 'delimiter'],

        // ⚠ One class both for the code (`EcrCode`, `R-B6`) and for the row key
        // (`7001001`, a GUID with hyphens): inside brackets the reader must see them
        // the same way regardless of whether the token starts with a letter or a digit. A number here
        // is NOT a number — `7001001` is a row name, and colouring it as a quantity
        // would hint that it can be computed with.
        [/[A-Za-z_0-9][\w-]*/, 'type.identifier'],

        [/./, 'invalid'],
      ],

      // ── Inside "[WHERE ...]": dynamic range predicate ──────────
      // An ordinary expression (`02b` §4.2), so numbers here are numbers.
      predicate: [
        [/[ \t\r\n]+/, 'white'],
        [/'/, { token: 'string.quote', next: '@string' }],
        [/\d+\.\d+/, 'number.float'],
        [/\d+/, 'number'],

        // Reference to a column of the same row: `[Category] = 'Fuel'`.
        [/\[/, { token: 'delimiter.square', next: '@reference' }],
        [/\]/, { token: 'delimiter.square', next: '@pop' }],

        [
          /[A-Za-z_]\w*/,
          {
            cases: {
              '@keywords': 'keyword',
              '@literals': 'constant.language',
              '@default': 'identifier',
            },
          },
        ],

        [/(<=|>=|<>|!=|==|&&|\|\||[-+*/%^&<>=])/, 'operator'],
        [/[(),]/, 'delimiter'],
        [/./, 'invalid'],
      ],

      // ── String literal ─────────────────────────────────────────────────
      // Escaping is DOUBLING the quote (`02b` §1), not a backslash.
      string: [
        [/''/, 'string.escape'],
        [/'/, { token: 'string.quote', next: '@pop' }],
        [/[^']+/, 'string'],
      ],
    },
  };
}

/**
 * Language configuration: brackets and auto-closing.
 *
 * ⚠ The quote does not auto-close inside a string: otherwise doubling `''` — the only
 * way to escape a quote in our language — would give four quotes every time.
 */
export function buildLanguageConfiguration(): LanguageConfiguration {
  return {
    brackets: [
      ['(', ')'],
      ['[', ']'],
    ],
    autoClosingPairs: [
      { open: '(', close: ')' },
      { open: '[', close: ']' },
      { open: "'", close: "'", notIn: ['string'] },
    ],
    surroundingPairs: [
      { open: '(', close: ')' },
      { open: '[', close: ']' },
      { open: "'", close: "'" },
    ],
    // ⛔ `comments` is deliberately not declared. With it Monaco provides Ctrl+/, which
    // would insert syntax that does not exist in the language — and an expression would become
    // unpublishable with one keystroke, with no hint why.
  };
}

// ─────────────────────────────────────────────────────────────────────────────
// Local types
// ─────────────────────────────────────────────────────────────────────────────

/** An action on a token in a Monarch rule. */
type TokenAction =
  | string
  | readonly string[]
  | { readonly token: string; readonly next?: string; readonly switchTo?: string }
  | { readonly cases: Readonly<Record<string, string>> };

/** One tokenization rule: a pattern and an action. */
export type TokenRule = readonly [RegExp, TokenAction];

/**
 * The shape of the Monarch definition used by this module.
 *
 * ⚠ Declared here rather than taken from `monaco-editor`: importing types from Monaco
 * would pull it into the module graph, and with it the decision about which chunk
 * this file ends up in. The structure is handed over as data and cast to
 * `monaco.languages.IMonarchLanguage` at the registration site.
 */
interface MonarchLanguage {
  readonly ignoreCase: boolean;
  readonly keywords: readonly string[];
  readonly literals: readonly string[];
  readonly functions: readonly string[];
  readonly brackets: readonly { open: string; close: string; token: string }[];
  readonly tokenizer: Readonly<Record<string, readonly TokenRule[]>>;
}

/** The shape of the language configuration used by this module. */
interface LanguageConfiguration {
  readonly brackets: readonly (readonly [string, string])[];
  readonly autoClosingPairs: readonly {
    readonly open: string;
    readonly close: string;
    readonly notIn?: readonly string[];
  }[];
  readonly surroundingPairs: readonly { readonly open: string; readonly close: string }[];
}
