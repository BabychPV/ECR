import { Suspense, useCallback, useRef, useState, type JSX } from 'react';
import { Popover, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import './gridKeyHint.css';
import { usePopoverEscape } from './usePopoverEscape';
import { CellLegend } from './CellLegend';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⛔ Grid chunk budget: the key list is loaded only when the help is opened.
const GridKeyHintList = lazyPart(() => import('./GridKeyHintList'), InlineNotLoaded);

/**
 * Visible key hint under the table and the "Keyboard shortcuts" help (`UI-41`).
 *
 * Mockup - `docs/design/hybrid/screen-document.js`: the hint lives in the grid's `aria-label` ("Arrow
 * keys move, Enter edits, Ctrl+V pastes from Excel", ~line 414) and `kbd: 'F9'` next to
 * "Recalculate" (~246). Task UI-41 asks to make it VISIBLE: the operator does not know the grid has
 * Enter/F2/Ctrl+V. So - one small dimmed line (KIT §1: calm by default) and
 * details on click (`Popover` - "detail without changing the screen", KIT §6.9).
 *
 * ⚠ A read-only sheet gets a different text: promising "Enter edits" where editing is closed
 * would be a hint that does not hold true.
 */
export function GridKeyHint({ readOnly }: { readonly readOnly: boolean }): JSX.Element {
  const [opened, setOpened] = useState(false);
  // ✎ DOCUX: Esc closes the help and returns focus to the button (`usePopoverEscape`).
  const button = useRef<HTMLButtonElement>(null);
  usePopoverEscape(opened, useCallback(() => setOpened(false), []), button);
  const hint = readOnly ? t('grid.keys.hintReadOnly') : t('grid.keys.hint');

  return (
    <div className="ecr-keyhint" data-grid-key-hint={readOnly ? 'read-only' : 'edit'}>
      <span className="ecr-keyhint-text" title={hint}>
        {hint}
      </span>
      {/* ✎ DOCUX: legend of cell marks - next to the key help. */}
      <CellLegend />
      <Popover opened={opened} onChange={setOpened} position="top-end" withArrow shadow="md" width={380}>
        <Popover.Target>
          <UnstyledButton
            ref={button}
            className="ecr-keyhint-btn"
            aria-expanded={opened}
            aria-haspopup="dialog"
            onClick={() => setOpened((value) => !value)}
            data-grid-key-help=""
            // ✎ fg5 (375 px): on a narrow screen - only the icon; the name stays for the screen reader and the tooltip.
            aria-label={t('grid.keys.help')}
            title={t('grid.keys.help')}
          >
            <span className="ecr-keyhint-icon" aria-hidden="true">
              ⌨
            </span>
            <span className="ecr-keyhint-label">{t('grid.keys.help')}</span>
          </UnstyledButton>
        </Popover.Target>
        <Popover.Dropdown aria-label={t('grid.keys.help')}>
          <Suspense fallback={null}>
            <GridKeyHintList readOnly={readOnly} />
          </Suspense>
        </Popover.Dropdown>
      </Popover>
    </div>
  );
}
