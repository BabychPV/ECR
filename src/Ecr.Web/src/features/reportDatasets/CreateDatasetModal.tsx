import { useState, type JSX } from 'react';
import { Alert, Button, FileInput, SegmentedControl, Stack, TextInput } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { t } from '@/shared/i18n';
import { DialogFooter, FormModal } from '@/shared/ui/FormModal';
import { hasAnyText, LocalizedInput, type LocalizedValue } from '@/shared/ui/LocalizedInput';
import { showApiError, showDone } from '@/shared/ui/notify';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { createReportDataset, sourceSchemaQuery } from './api';
import { emptySpec, isValidCode, isBaseShape, parseSpecText, specFromSource, type DatasetSpec } from './draftModel';
import { EmptySourcePick, pickMissing, pickSource, SourceTablePicker, type SourcePick } from './SourceTablePicker';

type CreateMode = 'table' | 'empty' | 'file';

/** The largest description file the form reads. */
const MaxFileBytes = 2 * 1024 * 1024;

/**
 * Dataset creation (PLAN.md 7.2), three inputs: from a template table (all its columns, mapped one to one — the main
 * path), empty (columns and sources are added in the editor), the description file `ecr-report-dataset.json`. The dataset is created with a
 * draft; the view appears after publication.
 */
export function CreateDatasetModal({
  opened,
  onClose,
  onCreated,
  initialCalcSubject,
}: {
  readonly opened: boolean;
  /** ✎ integ-calc-pi-4: code of the calculation flow chosen as a source in advance (a link from «External calculations»). */
  readonly initialCalcSubject?: string | null;
  readonly onClose: () => void;
  readonly onCreated: (datasetId: number) => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [mode, setMode] = useState<CreateMode>('table');
  const [code, setCode] = useState('');
  const [name, setName] = useState<LocalizedValue>({});
  const [consumer, setConsumer] = useState('');
  // The dialog is mounted already open and disappears from the tree on close: focus is returned by this hook, not Mantine's `returnFocus`.
  useRestoreFocus(opened);
  const [pick, setPick] = useState<SourcePick>(
    initialCalcSubject !== undefined && initialCalcSubject !== null && initialCalcSubject !== ''
      ? { ...EmptySourcePick, shape: 'CalcSubject', calcSubjectCode: initialCalcSubject }
      : EmptySourcePick,
  );
  const [fileSpec, setFileSpec] = useState<DatasetSpec | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [viewMissing, setViewMissing] = useState<string | null>(null);

  const source = pickSource(pick);
  const codeOk = isValidCode(code.trim());

  const create = useMutation({
    mutationFn: async (): Promise<number | null> => {
      const consumerText = consumer.trim().length === 0 ? null : consumer.trim();
      let spec: DatasetSpec;
      if (mode === 'file') {
        if (fileSpec === null) {
          return null;
        }

        spec = fileSpec;
      } else if (mode === 'table') {
        if (source === null) {
          return null;
        }

        const schema = await sourceSchemaQuery(source).queryFn();
        if (!schema.exists) {
          setViewMissing(schema.viewName);
          return null;
        }

        spec = specFromSource(code.trim(), name, consumerText, source, schema);
      } else {
        spec = emptySpec(code.trim(), name, consumerText);
      }

      return (await createReportDataset(spec)).datasetId;
    },
    onSuccess: async (datasetId) => {
      if (datasetId === null) {
        return;
      }

      await queryClient.invalidateQueries({ queryKey: queryKeys.reportDatasets.all() });
      showDone(t('reportDatasets.create.done'));
      onClose();
      onCreated(datasetId);
    },
    onError: showApiError,
  });
  const createLoading = usePendingLoading(create.isPending);

  const pickFile = async (file: File | null): Promise<void> => {
    setFileError(null);
    setFileSpec(null);
    if (file === null) {
      return;
    }

    if (file.size > MaxFileBytes) {
      setFileError(t('reportDatasets.create.fileTooBig'));
      return;
    }

    const parsed = parseSpecText(await file.text());
    if (parsed === null) {
      setFileError(t('reportDatasets.create.fileInvalid'));
      return;
    }

    setFileSpec(parsed);
  };

  const needed: string[] = [];
  if (mode === 'file') {
    if (fileSpec === null) {
      needed.push(t('reportDatasets.create.file'));
    }
  } else {
    if (!codeOk) {
      needed.push(t('reportDatasets.create.code'));
    }

    if (!hasAnyText(name)) {
      needed.push(t('reportDatasets.create.name'));
    }

    if (mode === 'table' && isBaseShape(pick.shape)) {
      needed.push(...pickMissing(pick));
    } else if (mode === 'table' && source === null) {
      needed.push(t('reportDatasets.create.table'));
    } else if (mode === 'table' && pickMissing(pick).length > 0) {
      // The flow is chosen but its permit type is not yet loaded (see `pickMissing`): we wait, we do not create without the permit header.
      needed.push(t('reportDatasets.create.table'));
    }
  }

  const viewHint = code.trim().length > 0 ? code.trim() : '…';

  return (
    <FormModal opened={opened} onClose={onClose} returnFocus={false} title={t('reportDatasets.create.title')} size={mode === 'table' ? 980 : 'lg'}>
      <Stack gap="sm">
        <SegmentedControl
          aria-label={t('reportDatasets.create.mode')}
          value={mode}
          onChange={(value) => {
            setMode(value === 'empty' || value === 'file' ? value : 'table');
            setViewMissing(null);
          }}
          data={[
            { value: 'table', label: t('reportDatasets.create.modeTable') },
            { value: 'empty', label: t('reportDatasets.create.modeEmpty') },
            { value: 'file', label: t('reportDatasets.create.modeFile') },
          ]}
        />

        {mode === 'file' ? (
          <FileInput
            label={t('reportDatasets.create.file')}
            description={t('reportDatasets.create.fileHint')}
            accept=".json,application/json"
            clearable
            error={fileError}
            onChange={(file) => void pickFile(file)}
          />
        ) : (
          <>
            <TextInput
              required
              label={t('reportDatasets.create.code')}
              description={t('reportDatasets.create.codeHint', { view: `rpt.ds_${viewHint}` })}
              value={code}
              error={code.trim().length > 0 && !codeOk ? t('reportDatasets.create.codeInvalid') : undefined}
              onChange={(event) => setCode(event.currentTarget.value)}
            />
            <LocalizedInput required label={t('reportDatasets.create.name')} value={name} onChange={setName} />
            <TextInput
              label={t('reportDatasets.create.consumer')}
              description={t('reportDatasets.create.consumerHint')}
              value={consumer}
              onChange={(event) => setConsumer(event.currentTarget.value)}
            />
          </>
        )}

        {mode === 'table' && (
          <SourceTablePicker
            value={pick}
            onChange={(next) => {
              setPick(next);
              setViewMissing(null);
            }}
          />
        )}

        {viewMissing !== null && (
          <Alert color="yellow" title={t('reportDatasets.create.viewMissingTitle')}>
            {pick.shape === 'CalcSubject'
              ? t('reportDatasets.create.calcViewMissing', { view: `rpt.${viewMissing}` })
              : isBaseShape(pick.shape)
                ? t(pick.shape === 'GasComposition' ? 'rds.check.gasMissing' : 'reportDatasets.base.viewMissing')
                : t('reportDatasets.create.viewMissing', { view: `rpt.${viewMissing}` })}
          </Alert>
        )}

        <StillNeeded fields={needed} />

        <DialogFooter>
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            data-dialog-primary
            disabled={needed.length > 0}
            loading={createLoading}
            onClick={() => {
              if (!opened || create.isPending) {
                return;
              }

              create.mutate();
            }}
          >
            {t('reportDatasets.create.submit')}
          </Button>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}
