import type { JSX } from 'react';
import { t } from '@/shared/i18n';
import './gridKeyHintList.css';

/*
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`, ✎ D-603 step 7): the key list is a LAZY module, loaded
 * only when the help is opened (`GridKeyHint.tsx`).
 */

/** Help row: keys (not translated) and what they do. */
interface ShortcutRow {
  readonly keys: string;
  readonly what: string;
  /** Only where editing is possible: a read-only sheet has no such row. */
  readonly edit?: true;
}

/*
 * ⚠ Each label is a separate call with a LITERAL (the catalog guard parses only this way).
 * ⚠ The list is only what is verified in code: arrows, Tab, Esc - RevoGrid; Enter/F2 - `f2Edit.ts`;
 * Ctrl+C/V — `clipboard.ts`/`bodyPaste.ts`; Ctrl+Z/Y/S — `shortcutKey.ts`; F9 — `isRecalculateKey`;
 * Shift+F5 — `isRefreshKey` (`liveRefresh/SheetLiveRefresh.tsx`);
 * Ctrl+K - the shell palette. PageUp/Home/Delete from the mockup are not promised until verified.
 */
function rows(): ShortcutRow[] {
  return [
    { keys: '↑ ↓ ← →', what: t('grid.keys.move') },
    { keys: 'Enter · F2', what: t('grid.keys.edit'), edit: true },
    { keys: 'Tab', what: t('grid.keys.tab'), edit: true },
    { keys: 'Esc', what: t('grid.keys.cancel'), edit: true },
    { keys: 'Ctrl+C', what: t('grid.keys.copy') },
    { keys: 'Ctrl+V', what: t('grid.keys.paste'), edit: true },
    { keys: 'Ctrl+Z · Ctrl+Y', what: t('grid.keys.undo'), edit: true },
    { keys: 'Ctrl+S', what: t('grid.keys.save'), edit: true },
    { keys: 'F9', what: t('grid.keys.recalc'), edit: true },
    // ✎ DOCUX L2: F8 / Shift+F8 — `needsInputStepKey` (`needsInputStore.ts`).
    { keys: 'F8 · Shift+F8', what: t('grid.keys.nextRequired'), edit: true },
    { keys: 'Shift+F5', what: t('grid.keys.refresh') },
    { keys: 'Ctrl+K', what: t('grid.keys.palette') },
    { keys: 'Ctrl+Shift+Enter', what: t('grid.keys.fullscreen') },
  ];
}

/** Key list (content of the popover help); on a read-only sheet - without editing keys. */
export default function GridKeyHintList({ readOnly }: { readonly readOnly: boolean }): JSX.Element {
  const list = rows().filter((row) => !readOnly || row.edit !== true);

  return (
    <dl className="ecr-keyhint-list">
      {list.map((row) => (
        <div key={row.keys} className="ecr-keyhint-row">
          <dt>
            <kbd>{row.keys}</kbd>
          </dt>
          <dd>{row.what}</dd>
        </div>
      ))}
    </dl>
  );
}
