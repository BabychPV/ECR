import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 7, порція 2, P1): системні перемикачі архіву — автопозначка «заархівовано» після закриття вікна
 * (`Projects.Archive.AutoMark`, рядка немає — вимкнено) і нічне перенесення готового року в архів
 * (`Projects.Archive.Transfer.Enabled`, рядка немає — УВІМКНЕНО, рішення власника 15.12). Право — глобальне
 * `Project.Manage` (перевіряє сервер).
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type ProjectArchiveSettingsView = Schemas['ProjectArchiveSettingsView'];
export type SaveProjectArchiveSettingsRequest = Schemas['SaveProjectArchiveSettingsRequest'];
export type ArchiveTransferPreviewView = Schemas['ArchiveTransferPreviewView'];

/** Ключ системних перемикачів архіву — поза префіксом `['projects']` (сторож `projectsQueryKey.guard`). */
export const projectArchiveSettingsKey = ['project-archive-settings'] as const;

/** ✎ archive-tails: ключ попереднього перегляду перенесення — під ключем налаштувань (збереження його перечитує). */
export const archiveTransferPreviewKey = ['project-archive-settings', 'transfer-preview'] as const;

/** `GET /api/v1/settings/project-archive` — чинні перемикачі. */
export function fetchProjectArchiveSettings(): Promise<ProjectArchiveSettingsView> {
  return apiFetch<ProjectArchiveSettingsView>('/api/v1/settings/project-archive');
}

/** `PUT /api/v1/settings/project-archive` — `null` у полі значення не змінює; сервер пише лише змінений ключ. */
export function saveProjectArchiveSettings(settings: SaveProjectArchiveSettingsRequest): Promise<ProjectArchiveSettingsView> {
  return apiFetch<ProjectArchiveSettingsView>('/api/v1/settings/project-archive', {
    method: 'PUT',
    body: JSON.stringify(settings),
  });
}

/**
 * ✎ archive-tails: `GET /api/v1/settings/project-archive/transfer-preview` — роки й проєкти, які нічне перенесення забрало б
 * найближчої ночі (незалежно від перемикача; `transferEnabled` — чинне значення). Лише читання.
 */
export function fetchArchiveTransferPreview(): Promise<ArchiveTransferPreviewView> {
  return apiFetch<ArchiveTransferPreviewView>('/api/v1/settings/project-archive/transfer-preview');
}
