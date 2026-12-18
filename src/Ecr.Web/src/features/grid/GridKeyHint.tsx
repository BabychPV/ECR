import { lazy, Suspense, useCallback, useRef, useState, type JSX } from 'react';
import { Popover, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import './gridKeyHint.css';
import { usePopoverEscape } from './usePopoverEscape';
import { CellLegend } from './CellLegend';

// ⛔ Бюджет чанка сітки: перелік клавіш вантажиться лише при відкритті довідки.
const GridKeyHintList = lazy(() => import('./GridKeyHintList'));

/**
 * Видима підказка клавіш під таблицею і довідка «Keyboard shortcuts» (`UI-41`).
 *
 * Макет — `docs/design/hybrid/screen-document.js`: підказка живе в `aria-label` сітки («Arrow
 * keys move, Enter edits, Ctrl+V pastes from Excel», ~рядок 414) і `kbd: 'F9'` біля
 * «Recalculate» (~246). Задача UI-41 просить зробити її ВИДИМОЮ: оператор не знає, що в сітці є
 * Enter/F2/Ctrl+V. Тому — один дрібний приглушений рядок (KIT §1: спокій за замовчуванням) і
 * подробиці за кліком (`Popover` — «подробиця без зміни екрана», KIT §6.9).
 *
 * ⚠ Аркуш лише для читання — інший текст: обіцяти «Enter edits» там, де редагування закрите,
 * означало б підказку, яка не справджується.
 */
export function GridKeyHint({ readOnly }: { readonly readOnly: boolean }): JSX.Element {
  const [opened, setOpened] = useState(false);
  // ✎ DOCUX: Esc закриває довідку й повертає фокус на кнопку (`usePopoverEscape`).
  const button = useRef<HTMLButtonElement>(null);
  usePopoverEscape(opened, useCallback(() => setOpened(false), []), button);
  const hint = readOnly ? t('grid.keys.hintReadOnly') : t('grid.keys.hint');

  return (
    <div className="ecr-keyhint" data-grid-key-hint={readOnly ? 'read-only' : 'edit'}>
      <span className="ecr-keyhint-text" title={hint}>
        {hint}
      </span>
      {/* ✎ DOCUX: легенда позначок комірок — поруч із довідкою клавіш. */}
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
            // ✎ fg5 (375 px): на вузькому екрані — лише значок; назва лишається для читалки й підказки.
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
