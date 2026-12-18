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
export type DeploymentWindowsView = Schemas['DeploymentWindowsView'];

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

/** `PUT /api/v1/settings/job-windows/{code}` — зберігає з причиною (`System.ManageJobSchedules`). */
export function saveJobWindow(code: string, value: string, reason: string): Promise<JobWindowPreview> {
  return apiFetch<JobWindowPreview>(`/api/v1/settings/job-windows/${encodeURIComponent(code)}`, {
    method: 'PUT',
    body: JSON.stringify({ value, reason } satisfies Schemas['SaveJobWindowRequest']),
  });
}

/**
 * ✎ огляд #1307: `PUT /api/v1/settings/job-windows/deployment-windows` — вікна викладки майданчика (дані, не код) з причиною;
 * порожній перелік — вікон немає.
 */
export function saveDeploymentWindows(value: string, reason: string): Promise<DeploymentWindowsView> {
  return apiFetch<DeploymentWindowsView>('/api/v1/settings/job-windows/deployment-windows', {
    method: 'PUT',
    body: JSON.stringify({ value, reason } satisfies Schemas['SaveDeploymentWindowsRequest']),
  });
}

/**
 * Чи текст — перелік вікон `HH:mm-HH:mm` через кому (крапку з комою, новий рядок), не більше `max`; порожній — так (вікон
 * немає). Те саме, що `DeploymentWindowList.Parse` на сервері (повтори сервер прибирає).
 */
export function isDeploymentWindowsText(text: string, max: number): boolean {
  const parts = text
    .split(/[,;\r\n]/)
    .map((part) => part.trim())
    .filter((part) => part !== '');
  return parts.length <= max && parts.every((part) => isJobTimeText('Window', part));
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
