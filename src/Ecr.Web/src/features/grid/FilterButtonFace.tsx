import type { JSX, ReactNode } from 'react';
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

/**
 * «Undo» / «Redo»: the word, or an arrow in a narrow toolbar. ⛔ In ru and kz the words did not fit at 1366 px with a panel open: the
 * toolbar took a second line and the table moved by 32 px. The button keeps its name for the reader (`aria-label`) and a tooltip.
 */
export function HistoryButtonFace({ redo = false, children }: { readonly redo?: boolean; readonly children: ReactNode }): JSX.Element {
  return (
    <>
      <span className="ecr-tb-text">{children}</span>
      <svg className="ecr-tb-icon" width={14} height={14} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
        <path d={redo ? 'M15 5l5 5-5 5M20 10H9a5 5 0 0 0 0 10h3' : 'M9 5l-5 5 5 5M4 10h11a5 5 0 0 1 0 10h-3'} />
      </svg>
    </>
  );
}
