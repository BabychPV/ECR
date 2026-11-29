import { useSyncExternalStore } from 'react';
import { applyDensity, density } from './preferences';

/**
 * Розмір тексту (`ux-inspector-textsize-required` AC-1): три стандартні — «A / A+ / A++».
 *
 * ⚠ Один кореневий атрибут `data-ecr-text-size` на `<html>`: `tokens.css` перемикає
 * `--mantine-scale` (усі розміри Mantine — шрифти, відступи, елементи керування) і
 * висоти рядків сітки. Жодних перевизначень по компонентах.
 * Дзеркало `density` (`preferences.ts`): локальний кеш першого рендера, значення сервера
 * (`textSize`, `BE-20`) перемагає.
 */
export type TextSize = 'normal' | 'large' | 'xlarge';

export const TextSizes: readonly TextSize[] = ['normal', 'large', 'xlarge'];

/** Ключ налаштування на сервері. */
export const TextSizePreferenceKey = 'textSize';

const TextSizeKey = 'ecr.textSize';

export function isTextSize(value: unknown): value is TextSize {
  return value === 'normal' || value === 'large' || value === 'xlarge';
}

/** Обраний розмір; без вибору — `normal`. Читання не падає ніколи (приватне вікно). */
export function textSize(): TextSize {
  return storedTextSize() ?? 'normal';
}

/** Розмір, який людина колись обирала; `null` — вибору не було (це вирішує, чи переносити на сервер). */
export function storedTextSize(): TextSize | null {
  try {
    const raw = globalThis.localStorage?.getItem(TextSizeKey);
    return isTextSize(raw) ? raw : null;
  } catch {
    return null;
  }
}

const chosenListeners = new Set<(value: TextSize) => void>();

/** Підписує на ВИБІР розміру (синхронізація з сервером); повертає відписку. */
export function onTextSizeChosen(listener: (value: TextSize) => void): () => void {
  chosenListeners.add(listener);

  return () => {
    chosenListeners.delete(listener);
  };
}

/** Запам'ятовує вибір розміру. */
export function setTextSize(value: TextSize): void {
  try {
    globalThis.localStorage?.setItem(TextSizeKey, value);
  } catch {
    // Налаштування вигляду — не привід ламати роботу.
  }

  for (const notify of [...chosenListeners]) notify(value);
}

const listeners = new Set<() => void>();

/** Застосовує розмір до документа (атрибут кореня; решту робить `tokens.css`). */
export function applyTextSize(value: TextSize): void {
  document.documentElement.dataset['ecrTextSize'] = value;

  // ⚠ Висота рядка залежить і від розміру тексту: RevoGrid бере її ЧИСЛОМ (`useRowHeight`),
  // а підписники щільності — ті самі, тож повторно «застосовуємо» щільність, щоб вони перечитали.
  applyDensity(density());

  for (const notify of [...listeners]) notify();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Підписка на розмір для компонента (перемикач). */
export function useTextSize(): TextSize {
  return useSyncExternalStore(subscribe, textSize, textSize);
}
