import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Report of moving a document to a new template version (ФВ-7.5) — a type from the generated schema. */
export type VersionMigrationReport = components['schemas']['DocumentVersionMigrationDto'];

/** A background move accepted into the queue: `jobId` for `GET /jobs/{jobId}` (D-2 RC15B). */
export type MigrationAccepted = components['schemas']['MigrationAcceptedResponse'];

/** The current version and the versions the document can be moved to. */
type VersionMigrationTargets = components['schemas']['DocumentVersionMigrationTargetsDto'];

/** The move scope chosen by the person (the contract also allows null — it is the same as WholeProject). */
export type VersionMigrationRangeChoice = 'WholeProject' | 'FromMonth';

/** Move mode: `Safe` — without data loss, `Presentation` — only appearance changes. */
export type VersionMigrationMode = components['schemas']['VersionMigrationMode'];

/**
 * The permission under which the server moves a document to a new template version —
 * a mirror of `MigrateDocumentVersionHandler.Permission`.
 */
export const MigrateDocumentVersionPermission = 'Template.Edit';

/**
 * Versions the document can be moved to: published versions of the same
 * template, except the current one.
 */
export function getVersionMigrationTargets(documentId: number): Promise<VersionMigrationTargets> {
  return apiFetch<VersionMigrationTargets>(`/api/v1/documents/${String(documentId)}/migrate-version`);
}

/** Move parameters. */
interface MigrateDocumentVersionParams {
  readonly documentId: number;
  readonly targetVersionId: number;
  readonly mode: VersionMigrationMode;
  /** `true` — report only, the server changes nothing. */
  readonly dryRun: boolean;
  /** ACC-OW: `true` - the person's consent to overwrite entered values with the new cell formula (the "Overwrite N values" dialog). */
  readonly acceptGuardedOverwrite?: boolean;
  /** Path and/or time of the database backup; required from `BackupConfirmationThreshold` values (otherwise 422 `migrateBackupRequired`). */
  readonly backupConfirmation?: string;
  /** RPT-STABLE Part B: move scope; without the field - the whole project. */
  readonly range?: VersionMigrationRangeChoice;
  /** Period X (`Year*100+No`) for `FromMonth`. */
  readonly fromPeriodKey?: number | null;
}

/**
 * From how many moved values the server requires backupConfirmation - a mirror of
 * `MigrateDocumentVersionHandler.DefaultBackupConfirmationThreshold` (human decision 21.10, option "b").
 * The dry-run report says `transferredValues`, so the dialog shows the field before the start, not after the task is refused.
 */
export const BackupConfirmationThreshold = 500_000;

const rangeFields = (params: { range?: VersionMigrationRangeChoice; fromPeriodKey?: number | null }): { range?: VersionMigrationRangeChoice; fromPeriodKey?: number } =>
  params.range === 'FromMonth' && params.fromPeriodKey != null
    ? { range: 'FromMonth', fromPeriodKey: params.fromPeriodKey }
    : {};

const backupField = (value: string | undefined): { backupConfirmation?: string } => {
  const trimmed = value?.trim() ?? '';

  return trimmed === '' ? {} : { backupConfirmation: trimmed };
};

/**
 * Moves a document to a new template version (ФВ-7.5) or, with `dryRun`,
 * only counts the consequences.
 *
 * ⚠ The template version lives on the project: the server moves all of the project's documents
 * together, the report says how many (`documentCount`). A mode without a strategy for changes —
 * `422` `ECR-SCHM-0422`; submitted or approved sheets — `409` `ECR-DOC-0409`.
 */
export function migrateDocumentVersion(params: MigrateDocumentVersionParams): Promise<VersionMigrationReport> {
  return apiFetch<VersionMigrationReport>(`/api/v1/documents/${String(params.documentId)}/migrate-version`, {
    method: 'POST',
    body: JSON.stringify({
      targetVersionId: params.targetVersionId,
      mode: params.mode,
      dryRun: params.dryRun,
      ...(params.acceptGuardedOverwrite === true ? { acceptGuardedOverwrite: true } : {}),
      ...rangeFields(params),
      // Synchronous path (a dry run is always synchronous; apply in the background goes through `startMigrateDocumentVersion`).
      async: false,
    } satisfies components['schemas']['MigrateDocumentVersionRequest']),
  });
}

/**
 * Puts the move to a new template version in the BACKGROUND (D-2 RC15B): `202` with `jobId`, not a report.
 *
 * ⛔ Moving a large project (millions of values) takes tens of minutes — longer than the proxy and browser timeout, so
 * a synchronous request would be cut off and the move would stay unclear. State, progress and result — `GET /jobs/{jobId}`
 * (`useJobStatus`). The server checks rights and target at once (`404`/`403`/`409`/`422`); a data-related
 * refusal (`ECR-SCHM-0422`) is returned by the task with state `Failed`, the documents stay on the old version.
 */
export function startMigrateDocumentVersion(
  params: Omit<MigrateDocumentVersionParams, 'dryRun'>,
): Promise<MigrationAccepted> {
  return apiFetch<MigrationAccepted>(`/api/v1/documents/${String(params.documentId)}/migrate-version`, {
    method: 'POST',
    body: JSON.stringify({
      targetVersionId: params.targetVersionId,
      mode: params.mode,
      dryRun: false,
      ...(params.acceptGuardedOverwrite === true ? { acceptGuardedOverwrite: true } : {}),
      ...backupField(params.backupConfirmation),
      ...rangeFields(params),
      async: true,
    } satisfies components['schemas']['MigrateDocumentVersionRequest']),
  });
}
