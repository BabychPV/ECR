import { Suspense, useCallback, useRef, useState, type JSX } from 'react';
import { Popover, UnstyledButton } from '@mantine/core';
import { t } from '@/shared/i18n';
import './gridKeyHint.css';
import { usePopoverEscape } from './usePopoverEscape';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⛔ Grid chunk budget: the legend rows are loaded only when the help is opened.
const CellLegendList = lazyPart(() => import('./CellLegendList'), InlineNotLoaded);

/**
 * ✎ DOCUX (coordinator's addition 26.11, approved by the human): a legend of cell marks - next to the key help under
 * the table. Each row is a sample drawn with THE SAME classes as a real cell, and an explanation in plain words.
 */
export function CellLegend(): JSX.Element {
  const [opened, setOpened] = useState(false);
  // ✎ DOCUX: Esc closes the help and returns focus to the button (`usePopoverEscape`).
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
