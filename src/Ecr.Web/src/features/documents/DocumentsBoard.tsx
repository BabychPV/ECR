import type { JSX } from 'react';
import { ActionIcon, Text } from '@mantine/core';
import { Link, useNavigate } from 'react-router-dom';
import type { DocumentSummary } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { SegmentBar } from '@/shared/ui/SegmentBar';
import { Timestamp } from '@/shared/ui/Timestamp';
import { EyeIcon, IssueCount } from './DocumentListMarks';
import { documentYearState, hasSheetStates, sheetLabels } from './documentSheets';
import { boardColumns, type BoardColumnId } from './documentsBoardModel';
import { DocumentStateBadge, NoApprovalState } from './NoApprovalChip';
import { LateEditsMark } from './LateEditsMark';
import { SourceChangedMark } from './SourceChangedMark';
import { StaleResultsMark, StaleResultsUndeterminedMark } from './StaleResultsMark';
import './documentsBoard.css';

interface DocumentsBoardProps {
  /** Documents of the CURRENT list page — the same as in the table, with the same filters. */
  readonly documents: readonly DocumentSummary[];
  readonly documentHref: (documentId: number) => string;
  /** Project code; `undefined` — the project list has not been read yet (then the code is not shown). */
  readonly projectCode: (projectId: number) => string | undefined;
  /** «Eye» — quick view in the drawer (`UI-29`); the page remembers the opener button itself. */
  readonly onQuickLook: (documentId: number, opener: HTMLButtonElement) => void;
  /** ✎ b14: started project periods (calendar, state ≠ Scheduled) for the per-year state; `undefined` — the calendar is in flight. */
  readonly startedOf?: (projectId: number) => ReadonlySet<number> | undefined;
}

/**
 * «Board» view of the document list (`UI-40`).
 *
 * Mockup — `docs/design/hybrid/screens-work.js`, the «/» screen (`paintBoard`, `.work-board`,
 * `.work-col`, `.work-bcard`), snapshot `ui-adoption/mockup/12-docs-board.png`: four columns
 * Draft · Waiting for approval · Returned or rejected · Approved, with a count in the header; a card —
 * key, name, sheet strip, «who · when», badge (only in «Returned or rejected»), «late» and
 * error count; «eye» — quick view.
 *
 * ⚠ No drag and drop: the mockup does not draw it, and the sheet state is changed only by workflow actions.
 * ⚠ A column is a `<section>` with a `<ul>` list: the reader announces «list, N items» (a11y from the task).
 * ⛔ P1 hidden sheets: everything on the card — only from the server response; `null` errors → «—».
 */
export function DocumentsBoard({ documents, documentHref, projectCode, onQuickLook, startedOf }: DocumentsBoardProps): JSX.Element {
  const navigate = useNavigate();
  const columns = boardColumns(documents, startedOf);

  return (
    <div className="ecr-board" data-documents-board="">
      {columns.map((column) => (
        <section
          key={column.id}
          className="ecr-board-col"
          aria-labelledby={`ecr-board-h-${column.id}`}
          data-board-column={column.id}
        >
          <div className="ecr-board-col-h">
            <h2 id={`ecr-board-h-${column.id}`} className="ecr-board-col-title">
              {columnLabel(column.id)}
            </h2>
            <span
              className="ecr-board-count"
              data-tone={column.attention && column.items.length > 0 ? 'warn' : undefined}
              data-board-count={column.items.length}
            >
              {column.items.length}
            </span>
          </div>

          {column.items.length === 0 ? (
            <p className="ecr-board-col-empty">{t('documents.board.nothingHere')}</p>
          ) : (
            <ul className="ecr-board-list">
              {column.items.map((document) => {
                const name = localized(document.nameL10n);
                const code = projectCode(document.projectId);
                const state = documentYearState(document, startedOf?.(document.projectId));
                const errors = document.errorCount;

                return (
                  <li
                    key={document.id}
                    className="ecr-board-card"
                    data-board-card={document.businessKey}
                    // Click on the card (outside the link and button) — the same as the link: mockup `card.onclick`.
                    onClick={(event) => {
                      if ((event.target as HTMLElement).closest('a,button') !== null) return;
                      navigate(documentHref(document.id));
                    }}
                  >
                    <div className="ecr-board-card-top">
                      <Link to={documentHref(document.id)} className="ecr-board-key">
                        {document.businessKey}
                      </Link>
                      <ActionIcon
                        size="sm"
                        variant="subtle"
                        color="gray"
                        aria-label={t('documents.quickLook', { key: document.businessKey })}
                        data-quick-look={document.id}
                        onClick={(event) => onQuickLook(document.id, event.currentTarget)}
                      >
                        <EyeIcon />
                      </ActionIcon>
                    </div>

                    <div className="ecr-board-name" title={name.length > 0 ? name : undefined}>
                      {name.length > 0 ? name : document.businessKey}
                      {code !== undefined && <span className="ecr-board-project"> · {code}</span>}
                    </div>

                    {/* ✎ D-450: the owner on the card — a separate row, because «who changed» below is another person.
                            `null` (no person or access narrowed) — no row, like the rest of the unknown on the card. */}
                    {typeof document.ownerDisplayName === 'string' && (
                      <div className="ecr-board-owner" data-board-owner="" title={document.ownerDisplayName}>
                        {t('documents.ownerOf', { name: document.ownerDisplayName })}
                      </div>
                    )}

                    {/* ✎ B147: the server returns Draft for sheets of a document without approval — a «drafts» strip is untrue. */}
                    {hasSheetStates(document) && state !== NoApprovalState ? (
                      <SegmentBar segments={sheetLabels(document)} />
                    ) : (
                      <Text size="xs" c="dimmed">
                        —
                      </Text>
                    )}

                    <div className="ecr-board-meta">
                      <span className="ecr-board-who">
                        {typeof document.modifiedByDisplayName === 'string' && (
                          <>{document.modifiedByDisplayName} · </>
                        )}
                        <Timestamp value={document.modifiedAt} dateOnly />
                      </span>
                      <span className="ecr-board-marks">
                        {(column.id === 'Rework' || column.id === 'NoState' || column.id === 'NoApproval') && state !== null && (
                          <DocumentStateBadge state={state} quiet />
                        )}
                        {document.hasLateEdits && <LateEditsMark />}
                        {document.sourceChangedPeriods !== undefined && document.sourceChangedPeriods !== null && <SourceChangedMark periods={document.sourceChangedPeriods} />}
                        {document.resultsStale === true && <StaleResultsMark since={document.resultsStaleSince} />}
                        {/* ✎ D-446: staleness is not determined — part of the document is closed to the reader. */}
                        {document.resultsStaleUndetermined === 'PartiallyHidden' && <StaleResultsUndeterminedMark />}
                        {errors === null || errors === undefined ? (
                          <span className="ecr-board-noissues" title={t('documents.issues')}>
                            —
                          </span>
                        ) : errors > 0 ? (
                          <IssueCount count={errors} />
                        ) : null}
                      </span>
                    </div>
                  </li>
                );
              })}
            </ul>
          )}
        </section>
      ))}
    </div>
  );
}

/*
 * ⚠ Each label — a separate call with a LITERAL: the catalog guard parses keys only this way
 * (as in `DocumentListFilterBar`).
 */
function columnLabel(id: BoardColumnId): string {
  switch (id) {
    case 'Draft':
      return t('documents.board.draft');
    case 'PartlySubmitted':
      return t('documents.statePartlySubmitted');
    case 'Submitted':
      return t('documents.board.waiting');
    case 'Rework':
      return t('documents.board.rework');
    case 'Approved':
      return t('documents.board.approved');
    case 'NoApproval':
      return t('workflow.noApproval');
    case 'NoState':
      return t('documents.board.noState');
  }
}
