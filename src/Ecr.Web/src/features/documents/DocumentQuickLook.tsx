import type { JSX, ReactNode } from 'react';
import { Alert, Box, Button, Group, Skeleton, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { DocumentSummary } from '@/api/types';
import { useTableStatus, type TableStatus } from '@/features/documents/api';
import { documentYearState, hasSheetStates, sheetLabels, type SheetLabel } from '@/features/documents/documentSheets';
import { DocumentStateBadge } from '@/features/documents/NoApprovalChip';
import { useWorkflowHistory, type WorkflowEvent } from '@/features/workflow/api';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { DetailDrawer, useDetailPanel } from '@/shared/ui/DetailDrawer';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { KeyValue } from '@/shared/ui/KeyValue';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';

/** How many latest events the «Latest changes» block shows (mockup — three or four). */
export const LatestChangesCount = 3;

interface DocumentQuickLookProps {
  /** Value of `?panel=` — the document identifier. */
  readonly panelId: string;

  /**
   * ✎ 08.11 (coordinator review, P2 D-466): the CURRENT period of the document's project (`isCurrent` of the calendar, `D-77`) — by it
   * the drawer shows sheets with state and fill level, «Can approve now» and «Latest changes» (the list is only by year).
   * A function of the project: a document outside the list page becomes known (and its project with it) only after a follow-up read.
   * `null` — the project has no current period (e.g. a draft); `undefined` — the calendar is still in flight.
   */
  readonly currentPeriodOf: (projectId: number) => number | null | undefined;

  /** List year — for the explanation «No open period in {year}». */
  readonly year: number;

  /** Row of the already loaded list page, if the document is on it. */
  readonly document?: DocumentSummary | undefined;

  /**
   * Whether the list page has already been read. ⚠ The document can be read separately
   * only AFTER it: otherwise on a direct `?panel=` link every open
   * would make an extra request before the list arrived.
   */
  readonly listReady: boolean;

  readonly projectCode: (projectId: number) => string | undefined;

  readonly documentHref: (documentId: number) => string;

  /** After closing (Esc, cross, «Close») — so the page returns focus to the opener. */
  readonly onClose?: (() => void) | undefined;

  /** ✎ b14: started periods of the project — the document state per year (the same as on the board and in counters). */
  readonly startedOf?: ((projectId: number) => ReadonlySet<number> | undefined) | undefined;
}

/**
 * Quick view of a document from the list (`UI-29`, mockup `screens-work.js` →
 * `ctx.panel('*')` on the «/» screen, `13-docs-quicklook.png`): sheets with state and
 * fill level, who changed it and when, three latest transitions; the actions «Close» and
 * «Open document».
 *
 * ⛔ Hidden sheet (P1, security): everything — only from server responses that are already
 * filtered by role (`sheets`/`sheetStates`, `tables/status`,
 * `workflow/history`). The drawer counts nothing «across all sheets»: a sheet that is not
 * in `sheets` appears neither as a row nor as a number.
 *
 * ~~⚠ «Owner» from the mockup is absent here: the server does not return the document author, and
 * `modifiedByDisplayName` is the last one who changed it. So the label is honest —
 * «Last changed by» (card `UI-29`).~~
 * ✎ D-450: the server returns the owner (`ownerDisplayName`) — the «Owner» row stands BEFORE «Last changed by», and these are different
 * people: the owner is responsible for the document, the last editor is only the last one who edited.
 *
 * ⚠ Requests — only of an open drawer (the component mounts on `?panel=`), and
 * only with a period: without it sheets have no states and tables have no instances.
 *
 * ✎ 08.11: the list is by year, so a list row carries no sheet states; month blocks are taken from the document card for the
 * current period (`GET /documents/{id}?periodKey=`), and above them there is a visible month label («For October 2026»).
 */
export function DocumentQuickLook({
  panelId,
  currentPeriodOf,
  year,
  document: fromList,
  listReady,
  projectCode,
  documentHref,
  onClose,
  startedOf,
}: DocumentQuickLookProps): JSX.Element | null {
  const documentId = Number(panelId);
  const valid = Number.isInteger(documentId) && documentId > 0;
  const [, setPanel] = useDetailPanel();
  const navigate = useNavigate();

  // A `?panel=` link to a document outside the loaded page — read it additionally.
  const fetched = useQuery({
    queryKey: ['document', documentId, null, 'quick-look'],
    queryFn: () => apiFetch<DocumentSummary>(`/api/v1/documents/${String(documentId)}`),
    enabled: valid && listReady && fromList === undefined,
  });

  // ⚠ `?? undefined`: an empty response (`null`) means «no document», not a document.
  const document = fromList ?? fetched.data ?? undefined;

  // Current period of the document's project (`D-77`): `undefined` — the document or calendar is still in flight.
  const periodKey = document === undefined ? undefined : currentPeriodOf(document.projectId);

  // D-466: `stepApproverNames` and sheet states for the month are returned only by the single-document card by PERIOD, the year list
  // does not carry them - so for the current period we always read the card additionally (even when the row is already on the page).
  const month = useQuery({
    queryKey: ['document', documentId, periodKey ?? null, 'quick-look'],
    queryFn: () => apiFetch<DocumentSummary>(`/api/v1/documents/${String(documentId)}?periodKey=${String(periodKey)}`),
    enabled: valid && typeof periodKey === 'number',
  });

  // Month blocks - only from the card for the current period: a year-list row does not have them, and «not read» ≠ «nobody there».
  const monthCard = typeof periodKey === 'number' ? (month.data ?? undefined) : undefined;

  if (!valid) return null;

  // F322: the drawer has no fields; it only says that what it shows is from before.
  const { notice } = keptRead(...(document === undefined ? [] : [fetched, month]));

  const name = document === undefined ? '' : localized(document.nameL10n);
  const title = document === undefined ? '' : name.length > 0 ? name : document.businessKey;
  const state = document === undefined ? null : documentYearState(document, startedOf?.(document.projectId));
  const project = document === undefined ? undefined : projectCode(document.projectId);
  const subtitle = document === undefined ? undefined : [name.length > 0 ? document.businessKey : null, project].filter(Boolean).join(' · ');

  return (
    <DetailDrawer
      panelId={panelId}
      title={title}
      subtitle={subtitle}
      badge={state === null ? undefined : <DocumentStateBadge state={state} />}
      closeLabel={t('documents.quickLookClose')}
      onClose={onClose}
      footer={
        <>
          <Button
            variant="default"
            onClick={() => {
              setPanel(null);
              onClose?.();
            }}
            data-quick-look-close=""
          >
            {t('common.close')}
          </Button>
          {document !== undefined && (
            <Button onClick={() => void navigate(documentHref(document.id))} data-quick-look-open="">
              {t('documents.openDocument')}
            </Button>
          )}
        </>
      }
    >
      {notice}
      {document === undefined ? (
        fetched.error !== null ? (
          <ErrorAlert error={fetched.error} onRetry={() => void fetched.refetch()} />
        ) : (
          <Skeleton height={120} radius="sm" />
        )
      ) : (
        <QuickLookBody
          document={document}
          periodKey={periodKey}
          year={year}
          detail={monthCard}
          detailError={typeof periodKey === 'number' ? month.error : null}
          onRetry={() => void month.refetch()}
        />
      )}
    </DetailDrawer>
  );
}

function QuickLookBody({
  document,
  periodKey,
  year,
  detail,
  detailError,
  onRetry,
}: {
  readonly document: DocumentSummary;
  readonly periodKey: number | null | undefined;
  readonly year: number;
  /** Document card for the current period (`GET /documents/{id}?periodKey=`) — sheet states and `stepApproverNames`. */
  readonly detail?: DocumentSummary | undefined;
  readonly detailError: Error | null;
  readonly onRetry: () => void;
}): JSX.Element {
  const month = typeof periodKey === 'number' ? periodKey : null;
  const withStates = month !== null && detail !== undefined && hasSheetStates(detail);

  return (
    <Stack gap="lg" data-quick-look={document.id}>
      {periodKey === undefined ? (
        <Skeleton height={48} radius="sm" />
      ) : month === null ? (
        <Text size="sm" c="dimmed" data-quick-look-no-period="">
          {t('documents.quickLookNoOpenPeriod', { year })}
        </Text>
      ) : (
        <Text size="sm" fw={500} data-quick-look-period={month}>
          {t('documents.quickLookForPeriod', {
            period: formatPeriodKey(month, document.periodKind ?? undefined) || String(month),
          })}
        </Text>
      )}

      {month !== null && detail === undefined && (
        detailError !== null ? <ErrorAlert error={detailError} onRetry={onRetry} /> : <Skeleton height={120} radius="sm" />
      )}

      {withStates && <SheetsSection document={detail} periodKey={month} />}

      {withStates && <StepApprovers names={detail.stepApproverNames} truncated={detail.stepApproverNamesTruncated} />}

      <Section title={t('documents.quickLookResponsible')}>
        <KeyValue
          wide
          items={[
            { label: t('documents.owner'), value: document.ownerDisplayName ?? null },
            { label: t('documents.lastChangedBy'), value: document.modifiedByDisplayName ?? null },
            {
              label: t('documents.updated'),
              value: document.modifiedAt === null || document.modifiedAt === undefined ? null : <Timestamp value={document.modifiedAt} />,
            },
          ]}
        />
      </Section>

      {withStates && <LatestChanges documentId={document.id} periodKey={month} sheets={sheetLabels(detail)} />}
    </Stack>
  );
}

/**
 * D-466 (AN-59, variant C): who CAN act at the current approval step of submitted sheets and copies.
 * `null` - nothing submitted / no period / narrowed reader: no block at all (not an empty row).
 * `[]` - submitted, but nobody can act: a text warning (not just colour). The submitter may be in the list (D-440).
 */
function StepApprovers({
  names,
  truncated,
}: {
  readonly names: readonly string[] | null | undefined;
  readonly truncated: boolean | undefined;
}): JSX.Element | null {
  if (names === null || names === undefined) return null;

  return (
    <Section title={t('documents.quickLookStepApprovers')}>
      {names.length === 0 ? (
        <Alert color="statusWarning" variant="light" data-quick-look-step-approvers-none="">
          {t('documents.quickLookStepApproversNone')}
        </Alert>
      ) : (
        <Text size="sm" data-quick-look-step-approvers="">
          {names.join(', ')}
          {truncated === true && <> {t('documents.quickLookStepApproversMore')}</>}
        </Text>
      )}
    </Section>
  );
}

function Section({ title, hint, children }: { readonly title: string; readonly hint?: string | undefined; readonly children: ReactNode }): JSX.Element {
  return (
    <Stack gap="xs" component="section">
      <Group gap="xs" align="baseline">
        <Title order={3} size="sm">
          {title}
        </Title>
        {hint !== undefined && (
          <Text size="xs" c="dimmed">
            {hint}
          </Text>
        )}
      </Group>
      {children}
    </Stack>
  );
}

/** Sheet fill level — from `TableStatusDto` of ITS tables only (`R-13`: there is something to enter). */
export function sheetFill(tables: readonly TableStatus[], sheetCode: string): { filled: number; total: number } {
  const own = tables.filter((table) => table.sheetCode === sheetCode && table.inputCells > 0);

  return { filled: own.filter((table) => table.filledCells >= table.inputCells).length, total: own.length };
}

function SheetsSection({ document, periodKey }: { readonly document: DocumentSummary; readonly periodKey: number }): JSX.Element {
  const tables = useTableStatus(document.id, periodKey);
  const sheets = sheetLabels(document);
  const approved = sheets.filter((sheet) => sheet.state === 'Approved').length;

  return (
    <Section title={t('documents.sheets')} hint={t('segments.approvedOf', { done: approved, total: sheets.length })}>
      <Box role="list" data-quick-look-sheets="">
        {sheets.map((sheet) => {
          const fill = tables.data === undefined ? null : sheetFill(tables.data, sheet.code);

          return (
            <Group
              key={sheet.code}
              role="listitem"
              justify="space-between"
              wrap="nowrap"
              py="xs"
              style={{ borderBottom: '1px solid var(--ecr-border)' }}
              data-quick-look-sheet={sheet.code}
            >
              <Box>
                <Text size="sm" fw={500}>
                  {sheet.label}
                </Text>
                {fill !== null && fill.total > 0 && (
                  <Text size="xs" c="dimmed" data-quick-look-fill={`${String(fill.filled)}/${String(fill.total)}`}>
                    {t('documents.quickLookTablesFilled', { filled: fill.filled, total: fill.total })}
                  </Text>
                )}
              </Box>
              <StatusBadge kind="sheet" state={sheet.state} quiet />
            </Group>
          );
        })}
      </Box>
      {/* Fill level was not read — the sheets are still visible, the reason is next to them. */}
      {tables.error !== null && <ErrorAlert error={tables.error} onRetry={() => void tables.refetch()} />}
    </Section>
  );
}

/** Latest events, newest first. */
export function latestEvents(events: readonly WorkflowEvent[], count = LatestChangesCount): WorkflowEvent[] {
  return [...events].sort((a, b) => b.at.localeCompare(a.at)).slice(0, count);
}

function LatestChanges({
  documentId,
  periodKey,
  sheets,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheets: readonly SheetLabel[];
}): JSX.Element | null {
  const history = useWorkflowHistory(documentId, periodKey, true);
  const labelOf = new Map(sheets.map((sheet) => [sheet.code, sheet.label]));

  /*
   * ⛔ Second line of defence for a hidden sheet: an event of a sheet that is not among
   * the visible ones (`sheets` from the same server response) is not shown, even
   * if the log returned it.
   */
  const again = keptRead(history);
  const events = history.data?.filter((event) => labelOf.has(event.sheetCode));

  // ⛔ `D15-06`: no history data — the block is not drawn (not «empty»).
  if (again.lost === null && events !== undefined && events.length === 0) return null;

  return (
    <Section title={t('documents.quickLookLatestChanges')}>
      {again.notice}
      {again.lost !== null ? (
        again.lost
      ) : events === undefined ? (
        <Skeleton height={48} radius="sm" />
      ) : (
        <Stack gap="xs" role="list" data-quick-look-changes="">
          {latestEvents(events).map((event, index) => (
            // ⚠ The event has no identifier of its own; the list is only read.
            <Group key={index} role="listitem" justify="space-between" wrap="nowrap" gap="sm" data-quick-look-event="">
              <Group gap="xs" wrap="nowrap">
                <Text size="sm" fw={500}>
                  {labelOf.get(event.sheetCode)}
                </Text>
                <StatusBadge kind="sheet" state={event.toState} quiet />
                {/* D-440: self-approval is visible here too, with the same text as in «More → History» (`WorkflowHistory`). */}
                {event.approvedBySubmitter && (
                  <Text size="xs" c="dimmed" data-quick-look-approved-by-submitter="">
                    {t('workflow.historyApprovedBySubmitter')}
                  </Text>
                )}
              </Group>
              <Text size="xs" c="dimmed">
                {event.byDisplayName} · <Timestamp value={event.at} />
              </Text>
            </Group>
          ))}
        </Stack>
      )}
    </Section>
  );
}
