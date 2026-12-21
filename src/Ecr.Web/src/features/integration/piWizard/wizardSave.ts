import { EcrApiError } from '@/api/client';
import type { SourceEntityStatus } from '@/api/types';
import { createEntityFieldMap, fetchMappingPreview, windowFrom } from '@/features/mapping/api';
import { setRegistrySyncPolicy } from '@/features/sources/registrySyncPolicyApi';
import { collectionPath } from '../AddSourceEntityModal';
import { addPiInputToStream } from '../piWizardApi';
import { createCollectionSchedule, listCollectionSchedules } from '../scheduleApi';
import { bindSourceEntityRegistry, createSourceEntity, setSourceEntityColumns } from '../sourceEntityApi';
import { valueColumns, type DestinationState } from './StepDestination';
import type { ScheduleState } from './StepSchedule';
import { columnsBody, cronOf, lookbackDaysFrom, type PickedObject, type WizardColumn } from './wizardModel';

/**
 * How much is already done. "Create" is several requests in a row; a refusal in the middle does not repeat what was done: a retry
 * continues from the same place. Destination steps are individual (`done`): reference binding, EACH mapping, policy, stream
 * input. ⛔ Otherwise a retry after the second mapping's refusal would create the first one again — `409 fieldMapDuplicate`, and the
 * wizard would never finish.
 */
export interface SaveProgress {
  readonly entityId: number | null;
  readonly columns: boolean;
  /** Completed destination steps: `bind`, `map:<column>`, `policy`, `input`. */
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

/** The entity and columns — what both "Create" and the probe read need (`dry-run` reads an already created entity). */
export type EntityInput = Pick<WizardInput, 'dataSourceId' | 'picked' | 'columns'>;

/**
 * Entity creation is ONE per wizard: "Create" and "Read months" take the same promise (see `PiSourceWizard`),
 * so concurrent requests do not give a second `POST /sources` and `409 sourceEntityDuplicate`.
 */
export type CreateEntity = () => Promise<number>;

/** Server: the entity code in this connection is already taken. */
export const EntityDuplicateKey = 'err.ECR-INT-0409.sourceEntityDuplicate';

export function isEntityDuplicate(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.extensions2?.['messageKey'] === EntityDuplicateKey;
}

/**
 * ✎ fx-live-1214-texts AC-3: an abandoned wizard leaves the entity (the probe read creates it). The next run on the same
 * object adopts it — but ONLY when it is used by nothing: no reference binding, no schedule and no mappings.
 * Could not prove it (the response differs, network) — we do not adopt: the "already collected" banner is more honest than overwriting a live one.
 *
 * @returns the entity id or `null` — adoption is not allowed.
 */
export async function adoptableEntityId(
  input: Pick<EntityInput, 'dataSourceId' | 'picked'>,
  existing: readonly SourceEntityStatus[],
): Promise<number | null> {
  const found = existing.find((entity) => entity.dataSourceId === input.dataSourceId && entity.code === input.picked.code);
  if (found === undefined || (found.registryDefId ?? null) !== null) return null;

  try {
    const [schedules, preview] = await Promise.all([
      listCollectionSchedules({ dataSource: found.dataSourceCode }),
      fetchMappingPreview(found.id, windowFrom(new Date())),
    ]);
    if (!Array.isArray(schedules) || !Array.isArray(preview.fields)) return null;

    return schedules.some((schedule) => schedule.sourceEntityId === found.id) || preview.fields.length > 0 ? null : found.id;
  } catch {
    return null;
  }
}

/** `POST /sources` for the chosen PI object; `409` on an abandoned entity — its adoption (`adoptableEntityId`). */
export async function createWizardEntity(
  input: Pick<EntityInput, 'dataSourceId' | 'picked'>,
  existing: readonly SourceEntityStatus[] = [],
): Promise<number> {
  try {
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
  } catch (error) {
    if (isEntityDuplicate(error)) {
      const adopted = await adoptableEntityId(input, existing);
      if (adopted !== null) return adopted;
    }
    throw error;
  }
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
 * Creates a collection entity from the wizard: entity → columns with roles → where to write → schedule. Each step is recorded in
 * `onProgress` right after success.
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
 * The probe read (step 4) reads the entity on the server, so it first creates it together with the columns — the same way as
 * "Create", and with the same accounting: "Create" then continues from where the probe read stopped.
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
        // Key is matched by sync by the external key; it goes into the field only when the field is set explicitly (the key field of a registry
        // created right here — "+ New registry"; choosing an existing registry does not offer Key).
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
