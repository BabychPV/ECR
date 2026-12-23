import { t } from '@/shared/i18n';

/**
 * The history row «source data after the submission»: the server keeps what came and how much (`cells=12`), the text is in the
 * language of the person. An unknown word is shown as it is, not dropped.
 */
export function sourceRefreshText(reason: string | null | undefined): string {
  const [what, count = ''] = (reason ?? '').split('=');
  switch (what) {
    case 'cells':
      return t('workflow.sourceRefreshed.cells', { count });
    case 'rowsRemoved':
      return t('workflow.sourceRefreshed.rowsRemoved', { count });
    case 'permitCells':
      return t('workflow.sourceRefreshed.permitCells', { count });
    default:
      return reason ?? '';
  }
}
