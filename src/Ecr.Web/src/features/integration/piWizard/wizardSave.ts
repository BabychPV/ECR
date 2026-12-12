import { createEntityFieldMap } from '@/features/mapping/api';
import { setRegistrySyncPolicy } from '@/features/sources/registrySyncPolicyApi';
import { collectionPath } from '../AddSourceEntityModal';
import { addPiInputToStream } from '../piWizardApi';
import { createCollectionSchedule } from '../scheduleApi';
import { bindSourceEntityRegistry, createSourceEntity, setSourceEntityColumns } from '../sourceEntityApi';
import { valueColumns, type DestinationState } from './StepDestination';
import type { ScheduleState } from './StepSchedule';
import { columnsBody, cronOf, lookbackDaysFrom, type PickedObject, type WizardColumn } from './wizardModel';

/**
 * Скільки вже зроблено. «Create» — кілька запитів поспіль; відмова посередині не повторює зроблене: повтор
 * продовжує з того ж місця (інакше другий клік давав би `409 sourceEntityDuplicate` на вже заведеній сутності).
 */
export interface SaveProgress {
  readonly entityId: number | null;
  readonly columns: boolean;
  readonly destination: boolean;
  readonly schedule: boolean;
}

export const NoProgress: SaveProgress = { entityId: null, columns: false, destination: false, schedule: false };

export interface WizardInput {
  readonly dataSourceId: number;
  readonly picked: PickedObject;
  readonly columns: readonly WizardColumn[];
  readonly destination: DestinationState;
  readonly schedule: ScheduleState;
}

/** Сутність і колонки — те, що потрібне і «Create», і пробному читанню (`dry-run` читає вже заведену сутність). */
export type EntityInput = Pick<WizardInput, 'dataSourceId' | 'picked' | 'columns'>;

/**
 * Заводить сутність збору з майстра: сутність → колонки з ролями → куди писати → розклад. Кожен крок фіксується в
 * `onProgress` одразу після успіху.
 */
export async function saveWizard(
  input: WizardInput,
  start: SaveProgress,
  onProgress: (progress: SaveProgress) => void,
): Promise<number> {
  let progress = start;
  const advance = (patch: Partial<SaveProgress>): void => {
    progress = { ...progress, ...patch };
    onProgress(progress);
  };

  const entityId = await ensureEntity(input, progress, advance);
  progress = { ...progress, entityId, columns: true };

  if (!progress.destination) {
    await writeDestination(entityId, input);
    advance({ destination: true });
  }

  const cron = cronOf(input.schedule.every);
  if (!progress.schedule && cron !== null) {
    await createCollectionSchedule({
      sourceEntityId: entityId,
      cron,
      isEnabled: true,
      lookbackDays: lookbackDaysFrom(input.schedule.historyFrom),
    });
    advance({ schedule: true });
  }

  return entityId;
}

/**
 * Пробне читання (крок 4) читає сутність на сервері, тож спершу її заводить разом із колонками — тим самим шляхом, що й
 * «Create», і з тим самим обліком: «Create» потім продовжує з місця, де зупинилось пробне читання.
 */
export async function prepareEntity(
  input: EntityInput,
  start: SaveProgress,
  onProgress: (progress: SaveProgress) => void,
): Promise<number> {
  let progress = start;

  return ensureEntity(input, progress, (patch) => {
    progress = { ...progress, ...patch };
    onProgress(progress);
  });
}

async function ensureEntity(
  input: EntityInput,
  progress: SaveProgress,
  advance: (patch: Partial<SaveProgress>) => void,
): Promise<number> {
  let entityId = progress.entityId;
  if (entityId === null) {
    const entity = await createSourceEntity({
      dataSourceId: input.dataSourceId,
      code: input.picked.code,
      displayName: input.picked.displayName,
      entityPath: collectionPath(input.picked.path),
      kind: input.picked.kind,
      sourceKind: 'External',
      keyAttribute: null,
    });
    entityId = entity.id;
    advance({ entityId });
  }

  if (!progress.columns) {
    await setSourceEntityColumns(entityId, columnsBody(input.picked, input.columns));
    advance({ columns: true });
  }

  return entityId;
}

async function writeDestination(entityId: number, input: WizardInput): Promise<void> {
  const destination = input.destination;
  const chosen = input.columns.filter((column) => column.selected);

  switch (destination.kind) {
    case 'Calc': {
      if (destination.calcSubjectId === null) return;
      await addPiInputToStream(destination.calcSubjectId, entityId);

      return;
    }
    case 'Registry': {
      if (destination.registryDefId === null) return;
      await bindSourceEntityRegistry(entityId, destination.registryDefId);
      for (const column of chosen) {
        const field = destination.registryFields[column.name];
        if (field === undefined || field === null || column.role === 'Key') continue;
        await createEntityFieldMap({
          sourceEntityId: entityId,
          sourceField: column.name,
          targetKind: 'RegistryField',
          targetRegistryFieldDefId: field,
          targetColumnDefId: null,
          targetRowKey: null,
          aggregation: null,
          sourceUnitId: null,
          targetUnitId: null,
        });
      }
      if (destination.missingPolicy !== 'MarkOrphaned') {
        await setRegistrySyncPolicy(entityId, {
          onMissingInSource: destination.missingPolicy,
          validFromAttribute: null,
          validToAttribute: null,
          validToInclusive: false,
        });
      }

      return;
    }
    case 'Cells': {
      for (const column of valueColumns(input.columns)) {
        const target = destination.cellTargets[column.name];
        if (target === undefined || target.rowKey === null || target.columnDefId === null) continue;
        await createEntityFieldMap({
          sourceEntityId: entityId,
          sourceField: column.name,
          targetKind: 'Column',
          targetColumnDefId: target.columnDefId,
          targetRegistryFieldDefId: null,
          targetRowKey: target.rowKey,
          aggregation: target.aggregation,
          sourceUnitId: null,
          targetUnitId: null,
        });
      }
    }
  }
}
