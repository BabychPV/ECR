import { useCallback, useEffect, useRef, useState, type JSX } from 'react';
import { Alert, Anchor, Box, Button, Group, Modal, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Hint } from '@/shared/ui/Hint';
import { DataSourcesQueryKey } from '../dataSourcesKey';
import { SourceEntitiesQueryKey } from '../sourceEntityApi';
import { streamReadKeys } from '../streamReads';
import { StepColumns } from './StepColumns';
import { destinationReady, EmptyDestination, StepDestination, type DestinationState } from './StepDestination';
import { defaultSchedule, StepSchedule, type ScheduleState } from './StepSchedule';
import { StepSource } from './StepSource';
import { MaximizeButton, ResizeHandles, useWizardFrame } from './wizardFrame';
import { TestReadPanel } from './TestReadPanel';
import { columnProblems, type PickedObject, type WizardColumn } from './wizardModel';
import { createWizardEntity, isEntityDuplicate, NoProgress, prepareEntity, saveWizard, type SaveProgress } from './wizardSave';

/** Wizard steps (layout 11.12: screens 2–5). */
const StepCount = 4;

/**
 * The "Add PI data · <connection>" wizard (integ-pi-source-wizard, link 6; layout approved by the human 11.12):
 * 1 Template → 2 Attributes → 3 Where to write → 4 Schedule and check. Writes nothing to PI (`D-44`); saves nothing
 * before "Create".
 *
 * ⚠ The owner keeps the dialog mounted only while it is open (`opened && <PiSourceWizard …/>`): the wizard state is its own for
 * each opening.
 */
export function PiSourceWizard({
  dataSourceId,
  dataSourceCode,
  existing,
  presetStream = null,
  onClose,
  onCreated,
}: {
  readonly dataSourceId: number;
  readonly dataSourceCode: string;
  readonly existing: readonly SourceEntityStatus[];
  /** "Add input from PI" from the stream page: step 3 — variant A with this stream. */
  readonly presetStream?: number | null;
  readonly onClose: () => void;
  readonly onCreated?: (entityId: number) => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [step, setStep] = useState(0);
  const [picked, setPickedState] = useState<PickedObject | null>(null);
  const [columns, setColumns] = useState<WizardColumn[] | null>(null);
  const session = useSession();
  // SRC-4: a stream input is a stream write; without the binding right variant A is unavailable (the default is then a reference).
  const canLinkStream = can(session.data, 'Integration.Manage') && can(session.data, 'Calculation.ManageSourceBinding');
  const [destination, setDestination] = useState<DestinationState>(
    presetStream === null ? EmptyDestination : { ...EmptyDestination, kind: 'Calc', calcSubjectId: presetStream },
  );
  // Rights come from the session: without the stream binding right the default variant A changes to a reference (B).
  const sessionLoaded = session.data !== undefined;
  useEffect(() => {
    if (sessionLoaded && !canLinkStream && presetStream === null) {
      setDestination((current) => (current.kind === 'Calc' ? { ...current, kind: 'Registry' } : current));
    }
  }, [sessionLoaded, canLinkStream, presetStream]);
  const [schedule, setSchedule] = useState<ScheduleState>(() => defaultSchedule());
  const [progress, setProgress] = useState<SaveProgress>(NoProgress);
  // The columns changed after the probe read — "Create" (or the next probe read) will write them again.
  const onColumns = useCallback((next: WizardColumn[] | null) => {
    setColumns(next);
    setProgress((current) => (current.columns ? { ...current, columns: false } : current));
  }, []);

  const setPicked = useCallback((next: PickedObject | null) => {
    setPickedState((previous) => {
      // Another object — other columns: the previous role choice means nothing here.
      if (
        previous?.code !== next?.code ||
        previous?.method !== next?.method ||
        previous?.sql !== next?.sql ||
        previous?.focus?.attribute !== next?.focus?.attribute
      )
        setColumns(null);

      return next;
    });
  }, []);

  // ONE entity creation per wizard: "Create" and "Read months" take the same promise — there will be no second `POST /sources` (and
  // `409 sourceEntityDuplicate`) even if both actions started together. A refusal frees the place for a retry.
  const entityPromise = useRef<Promise<number> | null>(null);
  const createEntity = useCallback((): Promise<number> => {
    if (picked === null) return Promise.reject(new Error('wizard incomplete'));
    entityPromise.current ??= createWizardEntity({ dataSourceId, picked }, existing).catch((error: unknown) => {
      entityPromise.current = null;
      throw error;
    });

    return entityPromise.current;
  }, [dataSourceId, picked, existing]);
  // ✎ integ-pi-wizard-inline-create: "+ New stream" in step 3 — the stream needs an input entity; it is created the same way
  // and with the same accounting as the probe read (`prepareEntity`), so "Create" continues from the same place.
  const ensureEntity = useCallback((): Promise<number> => {
    if (picked === null || columns === null) return Promise.reject(new Error('wizard incomplete'));

    return prepareEntity({ dataSourceId, picked, columns }, progress, setProgress, createEntity);
  }, [dataSourceId, picked, columns, progress, createEntity]);
  const [readPending, setReadPending] = useState(false);
  const [confirmClose, setConfirmClose] = useState(false);

  const save = useMutation({
    meta: { handled: true },
    mutationFn: () => {
      if (picked === null || columns === null) throw new Error('wizard incomplete');

      return saveWizard({ dataSourceId, picked, columns, destination, schedule }, progress, setProgress, createEntity);
    },
    onSuccess: (entityId) => {
      void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
      void queryClient.invalidateQueries({ queryKey: DataSourcesQueryKey });
      void queryClient.invalidateQueries({ queryKey: ['collection-schedules'] });
      void queryClient.invalidateQueries({ queryKey: ['mapping-preview'] });
      if (destination.kind === 'Calc' && destination.calcSubjectId !== null) {
        // Screen 7 shows stream inputs from `pipeline`/`stream` — without this the previous input would hang there for up to 5 min.
        void queryClient.invalidateQueries({ queryKey: streamReadKeys.pipeline(destination.calcSubjectId) });
        void queryClient.invalidateQueries({ queryKey: streamReadKeys.stream(destination.calcSubjectId) });
      }
      notifications.show({
        title: t('piWizard.created'),
        message: t('piWizard.createdNext', { name: picked?.code ?? '' }),
        autoClose: 12000,
      });
      onCreated?.(entityId);
      onClose();
    },
  });
  const saveLoading = usePendingLoading(save.isPending);
  // The entity is already created (by a probe read or a failed "Create"), and the wizard is not finished: closing does not remove it.
  // ⛔ An entity created by a probe read must be shown in "Sources" at once: without refreshing the list it "vanished" until
  // the page reload (b67 MED).
  const leave = (): void => {
    if (progress.entityId !== null) void queryClient.invalidateQueries({ queryKey: SourceEntitiesQueryKey });
    onClose();
  };
  const requestClose = (): void => {
    if (progress.entityId !== null && !save.isSuccess) setConfirmClose(true);
    else leave();
  };
  const duplicate = isEntityDuplicate(save.error) ? existing.find((entity) => entity.code === picked?.code) : undefined;

  const sourceLocked = step === 1 && progress.entityId !== null;
  const problems = picked === null || columns === null ? [] : columnProblems(picked, columns);
  const canNext =
    step === 0
      ? picked !== null
      : step === 1
        ? columns !== null && problems.length === 0
        : step === 2
          ? columns !== null && destinationReady(destination, columns)
          : true;

  const frame = useWizardFrame();
  const title = t('piWizard.title', { name: step === 0 || picked === null ? dataSourceCode : picked.code });
  const nextLabels = [t('piWizard.nextAttributes'), t('piWizard.nextWhere'), t('piWizard.nextSchedule'), t('piWizard.create')];

  return (
    <Modal.Root opened onClose={requestClose} closeOnClickOutside={false} data-pi-wizard={dataSourceId} styles={{ content: frame.contentStyle }}>
      <Modal.Overlay />
      <Modal.Content>
        <Modal.Header>
          <Modal.Title>
            <Text fw={500} size="lg" component="span">{title}</Text>
          </Modal.Title>
          <Group gap="xs" wrap="nowrap">
            <MaximizeButton frame={frame} />
            <Modal.CloseButton />
          </Group>
        </Modal.Header>
        <Modal.Body style={{ flex: 1, overflow: 'auto' }}>
      <Stack gap="md">
        <StepsBar step={step} />

        <Box mih={420}>
          {step === 0 && <StepSource dataSourceId={dataSourceId} existing={existing} picked={picked} onPick={setPicked} />}
          {step === 1 && picked !== null && (
            <StepColumns dataSourceId={dataSourceId} picked={picked} columns={columns} onColumns={onColumns} />
          )}
          {step === 2 && columns !== null && (
            <StepDestination
              dataSourceCode={dataSourceCode}
              columns={columns}
              state={destination}
              onState={setDestination}
              lockedStream={presetStream}
              canLinkStream={canLinkStream}
              inline={
                picked === null
                  ? undefined
                  : { suggestedCode: picked.code, suggestedName: picked.displayName ?? picked.code, ensureEntity }
              }
            />
          )}
          {step === 3 && picked !== null && columns !== null && (
            <StepSchedule
              state={schedule}
              onState={setSchedule}
              testRead={
                <TestReadPanel
                  input={{ dataSourceId, picked, columns }}
                  historyFrom={schedule.historyFrom}
                  progress={progress}
                  onProgress={setProgress}
                  createEntity={createEntity}
                  blocked={save.isPending}
                  onPendingChange={setReadPending}
                />
              }
            />
          )}
        </Box>

        {save.error !== null &&
          (isEntityDuplicate(save.error) ? (
            <Alert color="statusWarning" variant="light" title={t('piWizard.entityExists')} data-wizard-entity-exists="">
              <Stack gap="xs">
                <Text size="sm">{t('piWizard.entityExistsHint', { name: picked?.code ?? '' })}</Text>
                <Anchor
                  component={Link}
                  to={duplicate === undefined ? '/admin/sources' : `/admin/sources?entity=${String(duplicate.id)}`}
                  size="sm"
                  data-wizard-entity-exists-link=""
                >
                  {t('piWizard.entityExistsOpen')}
                </Anchor>
              </Stack>
            </Alert>
          ) : (
            <ErrorAlert error={save.error} />
          ))}

        <Group justify="flex-end" gap="xs">
          {step === 0 ? (
            <Button variant="default" onClick={requestClose} data-wizard-cancel="">
              {t('common.cancel')}
            </Button>
          ) : (
            // The entity is already created by a probe read — another PI object would mean a second entity: going back to the choice is not allowed.
            <Hint label={sourceLocked ? t('piWizard.sourceLocked') : ''} disabled={!sourceLocked}>
              <Button
                variant="default"
                onClick={() => setStep(step - 1)}
                disabled={save.isPending || sourceLocked}
                data-wizard-back=""
              >
                {t('piWizard.back')}
              </Button>
            </Hint>
          )}
          <Button
            // The probe read is still running — "Create" waits: both create the same entity.
            disabled={!canNext || (step === StepCount - 1 && readPending)}
            loading={saveLoading}
            onClick={() => {
              if (step < StepCount - 1) {
                setStep(step + 1);
              } else if (!save.isPending) {
                save.mutate();
              }
            }}
            data-wizard-next={step}
          >
            {nextLabels[step]}
          </Button>
        </Group>
      </Stack>
      <Modal
        opened={confirmClose}
        onClose={() => setConfirmClose(false)}
        title={t('piWizard.closeTitle')}
        size="sm"
        data-wizard-close-confirm=""
      >
        <Stack gap="md">
          <Text size="sm">{t('piWizard.closeEntityStays', { name: picked?.code ?? '' })}</Text>
          <Group justify="flex-end" gap="xs">
            <Button variant="default" onClick={() => setConfirmClose(false)} data-wizard-close-stay="">
              {t('piWizard.closeStay')}
            </Button>
            <Button onClick={leave} data-wizard-close-leave="">
              {t('piWizard.closeLeave')}
            </Button>
          </Group>
        </Stack>
      </Modal>
        </Modal.Body>
        <ResizeHandles frame={frame} />
      </Modal.Content>
    </Modal.Root>
  );
}

/** Step strip: the current one — theme colour, completed — "✓" and green. */
function StepsBar({ step }: { readonly step: number }): JSX.Element {
  const labels = [t('piWizard.stepTemplate'), t('piWizard.stepAttributes'), t('piWizard.stepWhere'), t('piWizard.stepSchedule')];

  return (
    <Group gap="xs" wrap="nowrap" role="list" aria-label={t('piWizard.steps')} data-wizard-steps={step}>
      {labels.map((label, index) => {
        const done = index < step;
        const on = index === step;
        const color = on
          ? 'var(--mantine-primary-color-filled)'
          : done
            ? 'var(--mantine-color-statusSuccess-filled)'
            : 'var(--mantine-color-default-border)';

        return (
          <Box
            key={label}
            role="listitem"
            aria-current={on ? 'step' : undefined}
            flex={1}
            px="sm"
            py="xs"
            style={{ borderBottom: `3px solid ${color}` }}
            data-wizard-step={index}
            data-wizard-step-state={on ? 'on' : done ? 'done' : 'todo'}
          >
            <Text size="sm" c={on ? 'inherit' : done ? 'statusSuccess' : 'dimmed'} fw={on ? 500 : undefined}>
              {`${String(index + 1)} ${label}${done ? ' ✓' : ''}`}
            </Text>
          </Box>
        );
      })}
    </Group>
  );
}
