import type { JSX } from 'react';
import { t } from '@/shared/i18n';

/**
 * What «+ Filter» looks like: the words, or a funnel when the toolbar is narrow (`gridToolbar.css` picks one by the toolbar's own
 * width). The button and its placeholder (while the filter module loads) use the same face, so nothing moves when it arrives.
 */
export function FilterButtonFace(): JSX.Element {
  return (
    <>
      <span className="ecr-tq-add-text">{t('grid.query.add')}</span>
      <svg className="ecr-tq-add-icon" width={14} height={14} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinejoin="round" aria-hidden="true" focusable="false">
        <path d="M4 5h16l-6 8v6l-4-2v-4z" />
      </svg>
    </>
  );
}
