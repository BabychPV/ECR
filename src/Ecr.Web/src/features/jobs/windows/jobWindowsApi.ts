import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ integ-job-windows-screen (рішення людини 17.12): час фонових задач — нічні вікна й щоденні запуски. Перелік задач
 * віддає СЕРВЕР (`JobWindowCatalog`): клієнт назв і кодів задач не знає, назву бере з `labelKey`.
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type JobWindowsView = Schemas['JobWindowsView'];
export type JobWindowView = Schemas['JobWindowView'];
export type JobWindowPreview = Schemas['JobWindowPreview'];

/** Значення `?tab=` вкладки розкладів екрана задач (посилання з картки здоров'я теж веде сюди). */
export const JobWindowsTab = 'windows';

/** Ключ кешу переліку. */
export const jobWindowsKey = ['job-windows'] as const;

/** `GET /api/v1/settings/job-windows` — задачі з чинним часом, джерелом, наступним і останнім запуском. */
export function fetchJobWindows(): Promise<JobWindowsView> {
  return apiFetch<JobWindowsView>('/api/v1/settings/job-windows');
}

/** `POST /api/v1/settings/job-windows/{code}/preview` — наслідки нового значення; нічого не змінює. */
export function previewJobWindow(code: string, value: string): Promise<JobWindowPreview> {
  return apiFetch<JobWindowPreview>(`/api/v1/settings/job-windows/${encodeURIComponent(code)}/preview`, {
    method: 'POST',
    body: JSON.stringify({ value } satisfies Schemas['JobWindowPreviewRequest']),
  });
}

/** `PUT /api/v1/settings/job-windows/{code}` — зберігає з причиною (`System.RunJob`). */
export function saveJobWindow(code: string, value: string, reason: string): Promise<JobWindowPreview> {
  return apiFetch<JobWindowPreview>(`/api/v1/settings/job-windows/${encodeURIComponent(code)}`, {
    method: 'PUT',
    body: JSON.stringify({ value, reason } satisfies Schemas['SaveJobWindowRequest']),
  });
}

/** Чи значення має форму виду задачі (`Window` — `HH:mm-HH:mm` з різними межами, `DailyAt` — `HH:mm`). */
export function isJobTimeText(kind: string, text: string): boolean {
  const time = /^([01]\d|2[0-3]):[0-5]\d$/;
  const parts = text.split('-').map((part) => part.trim());
  if (kind === 'Window') {
    return parts.length === 2 && time.test(parts[0] ?? '') && time.test(parts[1] ?? '') && parts[0] !== parts[1];
  }
  return parts.length === 1 && time.test(parts[0] ?? '');
}
