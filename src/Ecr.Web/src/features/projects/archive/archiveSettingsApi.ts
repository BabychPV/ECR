import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 7, portion 2, P1): system archive switches — auto-mark "archived" after the window closes
 * (`Projects.Archive.AutoMark`, no row — disabled) and nightly transfer of a ready year to the archive
 * (`Projects.Archive.Transfer.Enabled`, no row — ENABLED, owner decision 15.12). The right is global
 * `Project.Manage` (checked by the server).
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type ProjectArchiveSettingsView = Schemas['ProjectArchiveSettingsView'];
export type SaveProjectArchiveSettingsRequest = Schemas['SaveProjectArchiveSettingsRequest'];
export type ArchiveTransferPreviewView = Schemas['ArchiveTransferPreviewView'];

/** Key of the system archive switches — outside the `['projects']` prefix (guard `projectsQueryKey.guard`). */
export const projectArchiveSettingsKey = ['project-archive-settings'] as const;

/** ✎ archive-tails: key of the transfer preview — under the settings key (saving re-reads it). */
export const archiveTransferPreviewKey = ['project-archive-settings', 'transfer-preview'] as const;

/** `GET /api/v1/settings/project-archive` — the effective switches. */
export function fetchProjectArchiveSettings(): Promise<ProjectArchiveSettingsView> {
  return apiFetch<ProjectArchiveSettingsView>('/api/v1/settings/project-archive');
}

/** `PUT /api/v1/settings/project-archive` — `null` in a value field changes nothing; the server writes only the changed key. */
export function saveProjectArchiveSettings(settings: SaveProjectArchiveSettingsRequest): Promise<ProjectArchiveSettingsView> {
  return apiFetch<ProjectArchiveSettingsView>('/api/v1/settings/project-archive', {
    method: 'PUT',
    body: JSON.stringify(settings),
  });
}

/**
 * ✎ archive-tails: `GET /api/v1/settings/project-archive/transfer-preview` — years and projects the nightly transfer would take
 * tonight (regardless of the switch; `transferEnabled` — the effective value). Read-only.
 */
export function fetchArchiveTransferPreview(): Promise<ArchiveTransferPreviewView> {
  return apiFetch<ArchiveTransferPreviewView>('/api/v1/settings/project-archive/transfer-preview');
}
