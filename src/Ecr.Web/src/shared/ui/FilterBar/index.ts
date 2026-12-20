/**
 * Filter panel (`KIT.md` §6.3): a filter row with an address (`FilterBar`) and the
 * shared row structure used by all filter panels (`FilterRow`,
 * `FilterInline`). There is one entry point — this file.
 */
export { FilterBar, type FilterOption, type FilterSpec } from './FilterBar';
export { FilterInline, FilterRow, type FilterRowProps } from './FilterRow';
export { FilterHints, readerOnlyDescription } from './FilterHints';
