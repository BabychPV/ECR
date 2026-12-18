import { Suspense, lazy, useCallback, useState, type ReactNode } from 'react';
import type { BindingTarget } from './bindingModel';

// ⚠ Окремий чанк: ні конструктор таблиці, ні (згодом) сітка документа не несуть діалогу, доки його не відкрили.
// Бюджет: чанк сітки вже на стелі 185 КБ — тут лише `lazy`, без статичного імпорту діалогу.
const BindingModal = lazy(async () => ({ default: (await import('./BindingModal')).BindingModal }));

export interface BindingModalHandle {
  /** Відкриває «Прив'язати до PI…» для рядка/комірки або правку наявної прив'язки. */
  readonly open: (target: BindingTarget) => void;
  /** Вузол діалогу — покласти будь-де в дереві того, хто відкриває. */
  readonly modal: ReactNode;
}

/**
 * ✎ D-603 крок 8: точка входу «Прив'язати до PI…» — для конструктора таблиці зараз і для сітки документа згодом
 * (контекстне меню місячної комірки: `open({ tableDefId, rowKey, columnDefId, monthColumns })`).
 */
export function useBindingModal(): BindingModalHandle {
  const [state, setState] = useState<{ readonly target: BindingTarget; readonly seq: number } | null>(null);
  // Кожне відкриття — свіжий стан діалогу (інша комірка не успадковує форму попередньої).
  const open = useCallback((target: BindingTarget) => setState((prev) => ({ target, seq: (prev?.seq ?? 0) + 1 })), []);

  const modal =
    state === null ? null : (
      <Suspense fallback={null}>
        <BindingModal key={state.seq} target={state.target} opened onClose={() => setState(null)} />
      </Suspense>
    );

  return { open, modal };
}
