import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ integ-job-windows-screen (human decision 17.12): background job times - night windows and daily runs. The job list
 * is provided by the SERVER (`JobWindowCatalog`): the client does not know job names and codes, it takes the name from `labelKey`.
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type JobWindowsView = Schemas['JobWindowsView'];
export type JobWindowView = Schemas['JobWindowView'];
export type JobWindowPreview = Schemas['JobWindowPreview'];
export type DeploymentWindowsView = Schemas['DeploymentWindowsView'];

/** Value of `?tab=` of the schedules tab on the jobs screen (a link from the health card leads here too). */
export const JobWindowsTab = 'windows';

/** Cache key of the list. */
export const jobWindowsKey = ['job-windows'] as const;

/** `GET /api/v1/settings/job-windows` - jobs with the effective time, source, next and last run. */
export function fetchJobWindows(): Promise<JobWindowsView> {
  return apiFetch<JobWindowsView>('/api/v1/settings/job-windows');
}

/** `POST /api/v1/settings/job-windows/{code}/preview` - consequences of a new value; changes nothing. */
export function previewJobWindow(code: string, value: string): Promise<JobWindowPreview> {
  return apiFetch<JobWindowPreview>(`/api/v1/settings/job-windows/${encodeURIComponent(code)}/preview`, {
    method: 'POST',
    body: JSON.stringify({ value } satisfies Schemas['JobWindowPreviewRequest']),
  });
}

/** `PUT /api/v1/settings/job-windows/{code}` - saves with a reason (`System.ManageJobSchedules`). */
export function saveJobWindow(code: string, value: string, reason: string): Promise<JobWindowPreview> {
  return apiFetch<JobWindowPreview>(`/api/v1/settings/job-windows/${encodeURIComponent(code)}`, {
    method: 'PUT',
    body: JSON.stringify({ value, reason } satisfies Schemas['SaveJobWindowRequest']),
  });
}

/**
 * ✎ review #1307: `PUT /api/v1/settings/job-windows/deployment-windows` - site deployment windows (data, not code) with a reason;
 * an empty list - no windows.
 */
export function saveDeploymentWindows(value: string, reason: string): Promise<DeploymentWindowsView> {
  return apiFetch<DeploymentWindowsView>('/api/v1/settings/job-windows/deployment-windows', {
    method: 'PUT',
    body: JSON.stringify({ value, reason } satisfies Schemas['SaveDeploymentWindowsRequest']),
  });
}

/**
 * Whether the text is a list of windows `HH:mm-HH:mm` separated by commas (a semicolon, a new line), no more than `max`; empty - yes (no
 * windows). The same as `DeploymentWindowList.Parse` on the server (the server removes duplicates).
 */
export function isDeploymentWindowsText(text: string, max: number): boolean {
  const parts = text
    .split(/[,;\r\n]/)
    .map((part) => part.trim())
    .filter((part) => part !== '');
  return parts.length <= max && parts.every((part) => isJobTimeText('Window', part));
}

/** Whether the value has the shape of the job kind (`Window` - `HH:mm-HH:mm` with distinct bounds, `DailyAt` - `HH:mm`). */
export function isJobTimeText(kind: string, text: string): boolean {
  const time = /^([01]\d|2[0-3]):[0-5]\d$/;
  const parts = text.split('-').map((part) => part.trim());
  if (kind === 'Window') {
    return parts.length === 2 && time.test(parts[0] ?? '') && time.test(parts[1] ?? '') && parts[0] !== parts[1];
  }
  return parts.length === 1 && time.test(parts[0] ?? '');
}
