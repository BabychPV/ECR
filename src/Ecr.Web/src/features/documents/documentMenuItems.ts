import { useSyncExternalStore, type JSX } from 'react';

/**
 * ✎ perf-live-doc96 (бюджет маршруту D-132): пункти меню «More» документа (журнал, номер справи, перенос версії, доступ до
 * редагування, видалення) публікує лінивий `DocumentMenuActionsHost`, а читає рядок дій (`DocumentActionBar`, теж лінивий).
 * Сторінка документа цього сховища НЕ читає: інакше кожна публікація перемальовувала б її разом із хостом — по колу.
 *
 * ⛔ CI 48158453094 («Тести клієнта», воркер помер на `DocumentPage.yearCalcIssues`): хост публікує НОВІ елементи на кожен
 * свій рендер, і будити рядок дій щоразу — це коло «хост → рядок дій → … → хост», що їло CPU й купу без кінця. Тому
 * читачів будить лише зміна ВИДИМОГО (ключ, тип і прості пропси кожного пункту); свіжі замикання читач бере при
 * будь-якому своєму рендері — сховище завжди віддає останні опубліковані елементи.
 */
type Items = readonly (JSX.Element | null)[];

const empty: Items = [];
let current: Items = empty;
let signature = '';
let version = 0;
const listeners = new Set<() => void>();

function typeName(type: unknown): string {
  if (typeof type === 'string') return type;
  if (typeof type === 'function') {
    const named = type as { displayName?: string; name?: string };
    return named.displayName ?? named.name ?? '?';
  }
  return '?';
}

/** Видиме пункту: ключ, тип і прості пропси (рядки, числа, булеві; текст пункту — `children`-рядок). Функції — ні. */
function visibleOf(item: JSX.Element | null): string {
  if (item === null) return '-';
  const props = (item.props ?? {}) as Record<string, unknown>;
  const simple = Object.keys(props)
    .sort()
    .flatMap((name) => {
      const value = props[name];
      return value === null || typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean'
        ? [`${name}=${String(value)}`]
        : [];
    });
  return `${String(item.key)}:${typeName(item.type)}{${simple.join(',')}}`;
}

/** Хост публікує свої пункти (нові елементи на кожен свій рендер); `null` — хост пішов. */
export function publishDocumentMenuItems(items: Items | null): void {
  current = items ?? empty;
  const next = current.map(visibleOf).join('|');
  if (next === signature) return;
  signature = next;
  version += 1;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** Пункти меню «More» від хоста; поки він не завантажився — порожньо. */
export function useDocumentMenuItems(): Items {
  useSyncExternalStore(subscribe, () => version, () => 0);
  return current;
}
