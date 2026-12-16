import { useSyncExternalStore } from 'react';

/**
 * ✎ doc-head-a2 (макет A″, людина 16.12): сигнали між шапкою документа і власниками в інших чанках — без нових запитів.
 *
 * - «Document header» (`DocumentHeaderPanel`, свій чанк) публікує, скільки обов'язкових полів шапки ПОРОЖНІ за збереженими
 *   значеннями, і дію «показати їх». Правило те саме, що в сервера (`RequiredHeaderCheck`: поле `IsRequired`, значення
 *   порожнє чи лише пробіли) — сервер відмовить поданню з `ECR-HDR-0422`; шапка лише попереджає завчасно.
 * - Шапка просить відкрити «Compare versions» (`DocumentLogActions`, ледачий хост меню «More») — порівняння з поданим.
 */
export interface RequiredHeaderSignal {
  readonly missing: number;
  readonly reveal: () => void;
}

let required: RequiredHeaderSignal | null = null;
const requiredListeners = new Set<() => void>();

/** `null` — панелі немає (чанк ще вантажиться, документ без шапки, розмонтовано). */
export function publishRequiredHeader(next: RequiredHeaderSignal | null): void {
  if (required === next) return;
  if (required !== null && next !== null && required.missing === next.missing && required.reveal === next.reveal) return;
  required = next;
  for (const listener of requiredListeners) listener();
}

function subscribeRequired(listener: () => void): () => void {
  requiredListeners.add(listener);
  return () => {
    requiredListeners.delete(listener);
  };
}

export function useRequiredHeader(): RequiredHeaderSignal | null {
  return useSyncExternalStore(
    subscribeRequired,
    () => required,
    () => null,
  );
}

// --- «Compare with submitted» → діалог «Compare versions» ------------------------------------------------------------

const compareListeners = new Set<() => void>();
let comparePending = false;

/** Відкрити «Compare versions»; хоста ще немає (ледачий чанк) — він відкриє, щойно змонтується. */
export function requestCompareVersions(): void {
  if (compareListeners.size === 0) {
    comparePending = true;
    return;
  }
  for (const listener of compareListeners) listener();
}

/** Хост діалогів журналу підписується; повертає відписку. Запит, що прийшов до монтування, виконується одразу. */
export function onCompareVersionsRequest(listener: () => void): () => void {
  compareListeners.add(listener);
  if (comparePending) {
    comparePending = false;
    listener();
  }
  return () => {
    compareListeners.delete(listener);
  };
}
