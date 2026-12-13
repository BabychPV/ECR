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
 * продовжує з того ж місця. Кроки призначення — поштучно (`done`): прив'язка довідника, КОЖЕН мапінг, політика, вхід
 * потоку. ⛔ Інакше повтор після відмови другого мапінгу заводив би перший удруге — `409 fieldMapDuplicate`, і
 * майстер більше ніколи не завершився б.
 */
export interface SaveProgress {
  readonly entityId: number | null;
  readonly columns: boolean;
  /** Виконані кроки призначення: `bind`, `map:<колонка>`, `policy`, `input`. */
  readonly done: readonly string[];
  readonly destination: boolean;
  readonly schedule: boolean;
}

export const NoProgress: SaveProgress = { entityId: null, columns: false, done: [], destination: false, schedule: false };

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
 * Заведення сутності — ОДНЕ на майстер: «Create» і «Read months» беруть ту саму обіцянку (див. `PiSourceWizard`),
 * тож одночасні запити не дають другого `POST /sources` і `409 sourceEntityDuplicate`.
 */
export type CreateEntity = () => Promise<number>;

/** `POST /sources` для вибраного об'єкта PI. */
export async function createWizardEntity(input: Pick<EntityInput, 'dataSourceId' | 'picked'>): Promise<number> {
  const entity = await createSourceEntity({
    dataSourceId: input.dataSourceId,
    code: input.picked.code,
    displayName: input.picked.displayName,
    entityPath: collectionPath(input.picked.path),
    kind: input.picked.kind,
    sourceKind: 'External',
    keyAttribute: null,
  });

  return entity.id;
}

type Advance = (patch: Partial<SaveProgress>) => SaveProgress;

function tracker(start: SaveProgress, onProgress: (progress: SaveProgress) => void): Advance {
  let progress = start;

  return (patch) => {
    progress = { ...progress, ...patch };
    onProgress(progress);

    return progress;
  };
}

/**
 * Заводить сутність збору з майстра: сутність → колонки з ролями → куди писати → розклад. Кожен крок фіксується в
 * `onProgress` одразу після успіху.
 */
export async function saveWizard(
  input: WizardInput,
  start: SaveProgress,
  onProgress: (progress: SaveProgress) => void,
  createEntity: CreateEntity = () => createWizardEntity(input),
): Promise<number> {
  const advance = tracker(start, onProgress);
  let progress = start;
  const entityId = await ensureEntity(input, progress, (patch) => (progress = advance(patch)), createEntity);

  if (!progress.destination) {
    await writeDestination(entityId, input, progress.done, (step) => {
      progress = advance({ done: [...progress.done, step] });
    });
    progress = advance({ destination: true });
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
  createEntity: CreateEntity = () => createWizardEntity(input),
): Promise<number> {
  return ensureEntity(input, start, tracker(start, onProgress), createEntity);
}

async function ensureEntity(
  input: EntityInput,
  progress: SaveProgress,
  advance: (patch: Partial<SaveProgress>) => unknown,
  createEntity: CreateEntity,
): Promise<number> {
  let entityId = progress.entityId;
  if (entityId === null) {
    entityId = await createEntity();
    advance({ entityId });
  }

  if (!progress.columns) {
    await setSourceEntityColumns(entityId, columnsBody(input.picked, input.columns));
    advance({ columns: true });
  }

  return entityId;
}

async function writeDestination(
  entityId: number,
  input: WizardInput,
  done: readonly string[],
  mark: (step: string) => void,
): Promise<void> {
  const destination = input.destination;
  const chosen = input.columns.filter((column) => column.selected);
  const step = async (key: string, run: () => Promise<unknown>): Promise<void> => {
    if (done.includes(key)) return;
    await run();
    mark(key);
  };

  switch (destination.kind) {
    case 'Calc': {
      const calcSubjectId = destination.calcSubjectId;
      if (calcSubjectId === null) return;
      await step('input', () => addPiInputToStream(calcSubjectId, entityId));

      return;
    }
    case 'Registry': {
      const registryDefId = destination.registryDefId;
      if (registryDefId === null) return;
      await step('bind', () => bindSourceEntityRegistry(entityId, registryDefId));
      for (const column of chosen) {
        const field = destination.registryFields[column.name];
        // Key зіставляє синк за зовнішнім ключем; у поле він іде, лише коли поле задано явно (ключове поле довідника,
        // заведеного тут же — «+ New registry»; вибір наявного довідника Key не пропонує).
        if (field === undefined || field === null) continue;
        await step(`map:${column.name}`, () =>
          createEntityFieldMap({
            sourceEntityId: entityId,
            sourceField: column.name,
            targetKind: 'RegistryField',
            targetRegistryFieldDefId: field,
            targetColumnDefId: null,
            targetRowKey: null,
            aggregation: null,
            sourceUnitId: null,
            targetUnitId: null,
          }),
        );
      }
      if (destination.missingPolicy !== 'MarkOrphaned') {
        const onMissingInSource = destination.missingPolicy;
        await step('policy', () =>
          setRegistrySyncPolicy(entityId, {
            onMissingInSource,
            validFromAttribute: null,
            validToAttribute: null,
            validToInclusive: false,
          }),
        );
      }

      return;
    }
    case 'Cells': {
      for (const column of valueColumns(input.columns)) {
        const target = destination.cellTargets[column.name];
        if (target === undefined || target.rowKey === null || target.columnDefId === null) continue;
        const { rowKey, columnDefId, aggregation } = target;
        await step(`map:${column.name}`, () =>
          createEntityFieldMap({
            sourceEntityId: entityId,
            sourceField: column.name,
            targetKind: 'Column',
            targetColumnDefId: columnDefId,
            targetRegistryFieldDefId: null,
            targetRowKey: rowKey,
            aggregation,
            sourceUnitId: null,
            targetUnitId: null,
          }),
        );
      }
    }
  }
}
