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
    case 'results':
      return t('workflow.sourceRefreshed.results', { count });
    case 'rowsWaitToAdd':
      return t('workflow.sourceRefreshed.rowsWaitToAdd', { count });
    case 'rowsWaitToRemove':
      return t('workflow.sourceRefreshed.rowsWaitToRemove', { count });
    case 'permitCells':
      return t('workflow.sourceRefreshed.permitCells', { count });
    case 'refreshRequested':
      return t('workflow.sourceRefreshed.refreshRequested');
    default:
      return reason ?? '';
  }
}
