/**
 * List metrics strip (`UI-06`, layer 3).
 *
 * ⚠ A folder, not a single file: neighboring layer 3 components (`DataTable/`) are also
 * folders, and this is agreed in the directive (§2, "new folders `shared/ui/DataTable/**`
 * etc."). There is one entry point — this file.
 */
export {
  StatStrip,
  StatStripMaxItems,
  capItems,
  problemTone,
  type StatItem,
  type StatStripItems,
  type StatStripProps,
  type StatTone,
} from './StatStrip';
