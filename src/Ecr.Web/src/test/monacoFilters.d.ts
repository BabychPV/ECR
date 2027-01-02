/** The part of Monaco that measures how well a typed text fits an entry of the list. ⚠ Not public and without types of its own; only for tests. */
declare module 'monaco-editor/base/common/filters.js' {
  export const FuzzyScoreOptions: { readonly default: unknown };
  export function fuzzyScore(
    typed: string, typedLow: string, typedStart: number, word: string, wordLow: string, wordStart: number, options: unknown,
  ): readonly [number, ...number[]] | undefined;
}
