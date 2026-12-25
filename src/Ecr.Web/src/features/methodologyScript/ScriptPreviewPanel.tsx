import { Alert, Button, Group, Select, Stack, Text } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { useMemo, useState, type JSX } from 'react';
import { apiFetch } from '@/api/client';
import { scriptKeys } from './scriptQueryKeys';
import type { DocumentTableDto } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { listDocuments } from '@/features/documents/documentListApi';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { showApiError } from '@/shared/ui/notify';
import { truncatedOption } from '@/shared/ui/truncatedOption';
import { previewMethodologyScript } from './api';
import { ScriptPreviewTable } from './ScriptPreviewTable';
import { ScriptProblemsList } from './ScriptProblemsList';
import {
  buildPreviewRequest,
  defaultPeriodKey,
  singleTemplateCode,
  type PreviewSelection,
} from './scriptPreviewRequest';
import { testFromPreviewRow, type TestCaseForm } from './testCases';
import type {
  ScriptOutlineDto,
  ScriptPreviewDto,
  ScriptPreviewRowDto,
  ScriptPreviewTableDto,
} from './types';

export interface ScriptPreviewPanelProps {
  readonly methodologyId: number;
  readonly versionId: number;
  /** Current editor text: exactly what the preview computes. */
  readonly getText: () => string;
  readonly outline: ScriptOutlineDto | null;
  /** Substance code → reference record Id (for per-substance expectations). */
  readonly substanceEntryIds: Readonly<Record<string, number>>;
  /** "Create test from row": a ready-made test form. */
  readonly onCreateTest?: ((form: TestCaseForm) => void) | undefined;
  /** The selected period is passed upward: the golden set is run from it. */
  readonly onPeriodChange?: (periodKey: number | null) => void;
  /** Click on a problem in the "text has diagnostics" block: go to the position in the editor. */
  readonly onJump: (line: number, column: number) => void;
}

/**
 * Script preview on a document: document and period selection, "Run" (the current
 * editor text, nothing is written), a table of rows with state and numbers.
 */
export function ScriptPreviewPanel(props: ScriptPreviewPanelProps): JSX.Element {
  const { methodologyId, versionId, getText, outline, substanceEntryIds, onCreateTest } = props;

  const [documentId, setDocumentId] = useState<string | null>(null);
  const [periodKey, setPeriodKey] = useState<number | null>(null);
  const [tableInstanceId, setTableInstanceId] = useState<string | null>(null);
  const [search, setSearch] = useState('');
  const [debounced] = useDebouncedValue(search.trim(), 250);
  // ⛔ The result is bound to the document and period it was computed for: otherwise after a period change
  // (or a response arriving after the change) foreign numbers would stay on screen, and "Create test" would take the new period.
  const [result, setResult] = useState<PreviewRun | null>(null);

  const templateCode = singleTemplateCode(outline);

  const documents = useQuery({
    queryKey: scriptKeys.documents(templateCode, debounced),
    queryFn: () =>
      listDocuments({
        periodKey: null,
        limit: 50,
        ...(debounced === '' ? {} : { q: debounced }),
        ...(templateCode === null ? {} : { templateCode }),
      }),
    // The list and the line about its length stay while the next search is on its way.
    placeholderData: keepPreviousData,
  });

  const documentOptions = useMemo(
    () =>
      (documents.data?.items ?? []).map((document) => {
        const name = localized(document.nameL10n);
        return {
          value: String(document.id),
          label: name === '' ? document.businessKey : `${document.businessKey} · ${name}`,
        };
      }),
    [documents.data],
  );

  const selectedId = documentId === null ? null : Number(documentId);

  const tables = useQuery({
    queryKey: scriptKeys.documentTables(selectedId ?? 0, periodKey ?? 0),
    queryFn: () =>
      apiFetch<DocumentTableDto[]>(
        `/api/v1/documents/${String(selectedId)}/tables?periodKey=${String(periodKey)}`,
      ),
    enabled: selectedId !== null && periodKey !== null,
  });

  const tableOptions = useMemo(
    () =>
      (tables.data ?? [])
        .map((table) => ({
          value: String(table.tableInstanceId),
          label: table.tableCode,
        })),
    [tables.data],
  );

  const run = useMutation({
    mutationFn: (selection: PreviewSelection) => {
      const request = buildPreviewRequest(getText(), selection);
      if (request === null) return Promise.reject(new Error('preview selection is incomplete'));
      return previewMethodologyScript(methodologyId, versionId, request);
    },
    onSuccess: (preview, selection) => {
      if (selection.documentId === null || selection.periodKey === null) return;
      setResult({ preview, documentId: selection.documentId, periodKey: selection.periodKey });
    },
    onError: showApiError,
  });
  const shown =
    result !== null && result.documentId === selectedId && result.periodKey === periodKey ? result : null;
  const runLoading = usePendingLoading(run.isPending);

  const outputNames = useMemo(
    () => (outline?.outputs ?? []).map((output) => output.code),
    [outline],
  );

  const createTest =
    onCreateTest === undefined
      ? undefined
      : (row: ScriptPreviewRowDto, table: ScriptPreviewTableDto): void => {
          onCreateTest(
            testFromPreviewRow(row, {
              outline: outline ?? EmptyOutline,
              documentId: shown?.documentId ?? selectedId,
              periodKey: shown?.periodKey ?? periodKey ?? 0,
              tableInstanceId: table.tableInstanceId,
              substanceEntryIds,
            }),
          );
        };

  return (
    <Stack gap="sm" data-testid="script-preview-panel">
      <Group gap="sm" align="flex-end" wrap="wrap">
        <Select
          label={t('methodologyScript.preview.document')}
          placeholder={t('methodologyScript.preview.documentPlaceholder')}
          data={[...documentOptions, ...truncatedOption(documents.data)]}
          value={documentId}
          searchable
          clearable
          // ⛔ Enter on a highlighted current value does not clear it; clearing is only via the cross.
          allowDeselect={false}
          nothingFoundMessage={t('methodologyScript.preview.noDocuments')}
          searchValue={search}
          onSearchChange={setSearch}
          filter={({ options }) => options}
          miw={260}
          onChange={(value) => {
            setDocumentId(value);
            setTableInstanceId(null);
            setResult(null);
            const found = documents.data?.items.find((item) => String(item.id) === value);
            const period = defaultPeriodKey(found?.periodStates);
            if (period !== null && periodKey === null) {
              setPeriodKey(period);
              props.onPeriodChange?.(period);
            }
          }}
        />

        <PeriodPicker
          label={t('methodologyScript.preview.period')}
          value={periodKey}
          onChange={(value) => {
            setPeriodKey(value);
            setTableInstanceId(null);
            props.onPeriodChange?.(value);
          }}
        />

        <Select
          label={t('methodologyScript.preview.tableInstance')}
          placeholder={t('methodologyScript.preview.allTables')}
          data={tableOptions}
          value={tableInstanceId}
          onChange={setTableInstanceId}
          clearable
          disabled={tableOptions.length === 0}
          miw={160}
        />

        <Button
          disabled={selectedId === null || periodKey === null}
          loading={runLoading}
          onClick={() => {
            if (run.isPending) return;
            run.mutate({
              documentId: selectedId,
              periodKey,
              tableInstanceId: tableInstanceId === null ? null : Number(tableInstanceId),
            });
          }}
        >
          {t('methodologyScript.preview.run')}
        </Button>
      </Group>

      <Text size="xs" c="dimmed">
        {t('methodologyScript.preview.hint')}
      </Text>

      {shown !== null && shown.preview.diagnostics.length > 0 && (
        <Alert color="statusWarning" title={t('methodologyScript.preview.blocked')}>
          <ScriptProblemsList diagnostics={shown.preview.diagnostics} onJump={props.onJump} />
        </Alert>
      )}

      {/* PSS-21: PREVIEW limits (recalculation has none) as a separate explanation, so that #BUDGET and incomplete
          values are not read as a script error. */}
      {shown !== null && shown.preview.diagnostics.length === 0 && shown.preview.budgetExhausted === true && (
        <Alert
          color="statusWarning"
          title={t('methodologyScript.preview.budgetExhausted.title')}
          data-testid="script-preview-budget-exhausted"
        >
          {t('methodologyScript.preview.budgetExhausted')}
        </Alert>
      )}

      {shown !== null && shown.preview.diagnostics.length === 0 && hasTruncatedValues(shown.preview) && (
        <Alert color="gray" data-testid="script-preview-values-truncated">
          {t('methodologyScript.preview.valuesTruncated')}
        </Alert>
      )}

      {shown !== null && shown.preview.diagnostics.length === 0 && (
        <ScriptPreviewTable
          preview={shown.preview}
          outputNames={outputNames}
          {...(createTest === undefined ? {} : { onCreateTest: createTest })}
        />
      )}
    </Stack>
  );
}

/** Whether the values of at least one row were truncated by the preview response ceiling (50 000 per request). */
function hasTruncatedValues(preview: ScriptPreviewDto): boolean {
  return preview.tables.some((table) => table.rows.some((row) => row.valuesTruncated === true));
}

/** Preview result together with the selection it was computed for. */
interface PreviewRun {
  readonly preview: ScriptPreviewDto;
  readonly documentId: number;
  readonly periodKey: number;
}

const EmptyOutline: ScriptOutlineDto = {
  tables: [],
  inputs: [],
  outputs: [],
  substances: [],
  imports: [],
  constants: [],
  functions: [],
  variables: [],
};
