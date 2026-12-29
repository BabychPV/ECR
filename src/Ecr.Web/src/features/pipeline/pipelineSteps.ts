import type { MappingPreview, SourceEntityStatus } from '@/api/types';
import type { CollectionSchedule } from '@/features/integration/scheduleApi';
import { lastReadFailed } from '@/features/integration/sourcesPage/model';

/**
 * Data pipeline model of one source entity (`FR-14.3`, area 9;
 * `B21` §7, `B22` §2).
 *
 * ⚠ The steps are those the system REALLY performs for an entity, not the seven
 * declarative operations of `B22` (`source → join → filter → group → compute →
 * script → emit`): there is no declarative pipeline on the server (`BE-21c` is not
 * defined, `D-235`). So there are five steps here, and each relies on an existing
 * endpoint: connection → schedule → collection → mapping → write to the document.
 *
 * ⛔ The function is pure and separated from the view deliberately: "which step narrows the set to
 * zero" is exactly the `B21` §7 requirement, and it must be checked by a test, not by reviewing
 * the screen.
 */
export type PipelineStepKey = 'source' | 'schedule' | 'collect' | 'map' | 'emit';

/**
 * Step state.
 *
 * - `ok` — the step passes data on;
 * - `zero` — the FIRST step at which the set became empty (highlighted);
 * - `idle` — after the `zero` step: no data reached here, the step itself is not at fault;
 * - `warn` — the step works, but there is something to check (no schedule, run
 *   `Degraded`, points stay raw by the deliberate `RawOnly` choice);
 * - `off` — the step was turned off by a person (entity inactive, schedule disabled);
 * - `error` — the step is broken (last run `Failed`, schedule not set);
 * - `syncing` — ✎ all1217-pi-data-flow: data is still flowing (the stream sync is running) — instead of `idle` "data does not arrive".
 */
export type PipelineStepState = 'ok' | 'zero' | 'idle' | 'warn' | 'off' | 'error' | 'syncing';

/** One pipeline step. */
export interface PipelineStep {
  readonly key: PipelineStepKey;
  readonly state: PipelineStepState;

  /** How many real points of the preview window come out of the step; `null` — the step counts no points. */
  readonly points: number | null;
}

/** Model input: what the page has already read from existing endpoints. */
export interface PipelineInput {
  readonly entity: SourceEntityStatus;

  /** The entity's schedule: `null` — no schedule; `undefined` — the list is not yet read or was refused. */
  readonly schedule: CollectionSchedule | null | undefined;

  /** Mapping preview on real rows; `undefined` — not yet read. */
  readonly preview: MappingPreview | undefined;
}

/** The entity's schedule from the schedule list of its connection. */
export function scheduleOf(
  schedules: readonly CollectionSchedule[] | undefined,
  sourceEntityId: number,
): CollectionSchedule | null | undefined {
  if (schedules === undefined) return undefined;

  return schedules.find((row) => row.sourceEntityId === sourceEntityId) ?? null;
}

/** Window points that fall under EFFECTIVE mappings (a paused one writes no values). */
export function mappedPoints(preview: MappingPreview): number {
  return preview.fields
    .filter((field) => field.isActive)
    .reduce((sum, field) => sum + field.pointCount, 0);
}

/** Window points that reach a document cell (`Materialized`). */
export function emittedPoints(preview: MappingPreview): number {
  return preview.fields
    .filter((field) => field.isActive && field.outcome === 'Materialized')
    .reduce((sum, field) => sum + field.pointCount, 0);
}

/**
 * Points that the effective mappings deliberately leave raw (`RawOnly`, `D-118`).
 *
 * ⚠ This is a person's choice, not a defect: such points do not go into the document, but
 * the write step is not considered "narrowed to zero" because of them.
 */
function rawOnlyPoints(preview: MappingPreview): number {
  return preview.fields
    .filter((field) => field.isActive && field.outcome === 'RawOnly')
    .reduce((sum, field) => sum + field.pointCount, 0);
}

function sourceState(entity: SourceEntityStatus): PipelineStepState {
  if (!entity.isActive) return 'off';
  if (lastReadFailed(entity)) return 'error';
  if (entity.lastRun?.status === 'Degraded') return 'warn';

  return 'ok';
}

function scheduleState(schedule: CollectionSchedule | null | undefined): PipelineStepState {
  // ⚠ An unread list is not "no schedule": saying "none" in place of
  // a refusal would mean suggesting to create a second schedule on top of the existing one.
  if (schedule === undefined) return 'ok';
  if (schedule === null) return 'warn';
  if (schedule.lastError !== null) return 'error';
  if (!schedule.isEnabled) return 'off';

  return 'ok';
}

/**
 * Pipeline steps with state and the number of points after each.
 *
 * ⛔ Only the FIRST step where the set became empty is highlighted. The following ones
 * are marked `idle`: highlighting all three would tell the person "broken in
 * three places" when the cause is one — and they would start looking in the wrong place.
 */
export function pipelineSteps({ entity, schedule, preview }: PipelineInput): PipelineStep[] {
  const steps: PipelineStep[] = [
    { key: 'source', state: sourceState(entity), points: null },
    { key: 'schedule', state: scheduleState(schedule), points: null },
  ];

  // ⚠ The server does not preview an inactive entity (mapping preview takes only
  // active ones, otherwise 404): no data reaches steps 3–5 — the reason is already
  // named at step 1 ("Off"), so the rest are `idle`, not an error.
  if (!entity.isActive) {
    return [
      ...steps,
      { key: 'collect', state: 'idle', points: null },
      { key: 'map', state: 'idle', points: null },
      { key: 'emit', state: 'idle', points: null },
    ];
  }

  if (preview === undefined) {
    return [
      ...steps,
      { key: 'collect', state: 'ok', points: null },
      { key: 'map', state: 'ok', points: null },
      { key: 'emit', state: 'ok', points: null },
    ];
  }

  const counted: { key: PipelineStepKey; points: number; raw?: number }[] = [
    { key: 'collect', points: preview.pointsSeen },
    { key: 'map', points: mappedPoints(preview) },
    { key: 'emit', points: emittedPoints(preview), raw: rawOnlyPoints(preview) },
  ];

  let narrowed = false;

  for (const step of counted) {
    let state: PipelineStepState;

    if (narrowed) {
      state = 'idle';
    } else if (step.points > 0) {
      state = 'ok';
    } else if ((step.raw ?? 0) > 0) {
      // Everything reached the write, but stays raw by the person's choice.
      state = 'warn';
    } else {
      state = 'zero';
      narrowed = true;
    }

    steps.push({ key: step.key, state, points: step.points });
  }

  return steps;
}

/** The step that narrowed the set to zero; `null` — data reaches the end. */
export function narrowingStep(steps: readonly PipelineStep[]): PipelineStepKey | null {
  return steps.find((step) => step.state === 'zero')?.key ?? null;
}
