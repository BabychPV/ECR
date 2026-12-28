import type { JSX, ReactNode } from 'react';
import { EcrApiError } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Notice } from './parts';

/** The answer of `GET /api/v1/sources`, as the page has it. */
export interface ReadsQuery {
  readonly data: readonly SourceEntityStatus[] | undefined;
  readonly error: unknown;
  readonly isPending: boolean;
  readonly refetch: () => unknown;
}

/** The states of "What is read" that are not the list: loading, a refusal, an error, nothing yet. */
export function ReadsState({
  query,
  empty,
  emptyTitle,
  emptyHint,
  children,
}: {
  readonly query: ReadsQuery;
  readonly empty: boolean;
  readonly emptyTitle: string;
  readonly emptyHint: string;
  readonly children: ReactNode;
}): JSX.Element {
  if (query.data === undefined && query.error !== null) {
    return query.error instanceof EcrApiError && query.error.problem.status === 403 ? (
      <div data-table-state="denied">
        <Notice tone="info">
          <strong>{t('sources.page.noRight')}</strong>
          <br />
          {t('sources.page.noRightHint')}
        </Notice>
        <ErrorAlert error={query.error} />
      </div>
    ) : (
      <div data-table-state="error">
        <ErrorAlert error={query.error} onRetry={() => void query.refetch()} />
      </div>
    );
  }
  if (query.data === undefined) return <LoadingRows />;
  if (empty) {
    return (
      <div className="ecr-src-empty" data-table-state="empty">
        <h3>{emptyTitle}</h3>
        <p>{emptyHint}</p>
      </div>
    );
  }

  return (
    <>
      {/* The list is from an earlier answer: it stays, and the failure is said. */}
      {query.error !== null && <ErrorAlert error={query.error} onRetry={() => void query.refetch()} />}
      {children}
    </>
  );
}

/** Grey lines in the place of the rows that are being loaded. */
export function LoadingRows(): JSX.Element {
  return (
    <div role="status" aria-label={t('common.loading')} data-table-state="loading">
      {Array.from({ length: 8 }, (_, row) => (
        <div key={row} className="ecr-src-skeleton" aria-hidden="true">
          {Array.from({ length: 5 }, (_unused, cell) => (
            <span key={cell} />
          ))}
        </div>
      ))}
    </div>
  );
}
