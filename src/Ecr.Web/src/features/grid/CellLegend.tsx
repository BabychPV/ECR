import { lazy, Suspense, useCallback, useRef, useState, type JSX } from 'react';
import { Popover, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import './gridKeyHint.css';
import { usePopoverEscape } from './usePopoverEscape';

// ⛔ Бюджет чанка сітки: рядки легенди вантажаться лише при відкритті довідки.
const CellLegendList = lazy(() => import('./CellLegendList'));

/**
 * ✎ DOCUX (доповнення координатора 26.11, схвалено людиною): легенда позначок комірок — поруч із довідкою клавіш під
 * таблицею. Кожен рядок — зразок, намальований ТИМИ САМИМИ класами, що справжня комірка, і пояснення простими словами.
 */
export function CellLegend(): JSX.Element {
  const [opened, setOpened] = useState(false);
  // ✎ DOCUX: Esc закриває довідку й повертає фокус на кнопку (`usePopoverEscape`).
  const button = useRef<HTMLButtonElement>(null);
  usePopoverEscape(opened, useCallback(() => setOpened(false), []), button);

  return (
    <Popover opened={opened} onChange={setOpened} position="top-end" withArrow shadow="md" width={420}>
      <Popover.Target>
        <UnstyledButton
          ref={button}
          className="ecr-keyhint-btn"
          aria-expanded={opened}
          aria-haspopup="dialog"
          onClick={() => setOpened((value) => !value)}
          data-grid-legend=""
          aria-label={t('grid.legend.title')}
          title={t('grid.legend.title')}
        >
          <span className="ecr-keyhint-icon" aria-hidden="true">
            ◫
          </span>
          <span className="ecr-keyhint-label">{t('grid.legend.title')}</span>
        </UnstyledButton>
      </Popover.Target>
      <Popover.Dropdown aria-label={t('grid.legend.title')}>
        <Suspense fallback={null}>
          <CellLegendList />
        </Suspense>
      </Popover.Dropdown>
    </Popover>
  );
}
