import type { JSX } from 'react';
import { t } from '@/shared/i18n';

/*
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`, ✎ D-603 крок 7): перелік клавіш — ЛІНИВИЙ модуль, вантажиться
 * лише при відкритті довідки (`GridKeyHint.tsx`).
 */

/** Рядок довідки: клавіші (не перекладаються) і що вони роблять. */
interface ShortcutRow {
  readonly keys: string;
  readonly what: string;
  /** Лише там, де можна редагувати: на аркуші лише для читання рядка немає. */
  readonly edit?: true;
}

/*
 * ⚠ Кожен підпис — окремим викликом із ЛІТЕРАЛОМ (сторож каталогу розбирає лише так).
 * ⚠ Перелік — лише те, що в коді перевірено: стрілки, Tab, Esc — RevoGrid; Enter/F2 — `f2Edit.ts`;
 * Ctrl+C/V — `clipboard.ts`/`bodyPaste.ts`; Ctrl+Z/Y/S — `shortcutKey.ts`; F9 — `isRecalculateKey`;
 * Shift+F5 — `isRefreshKey` (`liveRefresh/SheetLiveRefresh.tsx`);
 * Ctrl+K — палітра оболонки. PageUp/Home/Delete з макета не обіцяємо, доки їх не перевірено.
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

/** Перелік клавіш (вміст спливної довідки); на аркуші лише для читання — без клавіш редагування. */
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
