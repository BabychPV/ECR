import { Suspense, lazy, useCallback, useState, type ReactNode } from 'react';
import type { LegacyScope } from './legacyConversionModel';

// ⚠ Окремий чанк: сторінка сутності джерела й вкладка «PI» конструктора не несуть діалогу, доки його не відкрили.
const LegacyConvertModal = lazy(async () => ({ default: (await import('./LegacyConvertModal')).LegacyConvertModal }));

export interface LegacyConvertTarget {
  /** Межі переводу. */
  readonly scope: LegacyScope;
  /** Ширші межі на вибір (з таблиці — уся версія шаблону). */
  readonly wider?: LegacyScope | null;
}

export interface LegacyConvertModalHandle {
  /** Відкриває «Перевести на прив'язку» для меж. */
  readonly open: (target: LegacyConvertTarget) => void;
  /** Вузол діалогу — покласти будь-де в дереві того, хто відкриває. */
  readonly modal: ReactNode;
}

/** ✎ D-603 крок 10: точка входу «Перевести на прив'язку…» — сторінка сутності джерела і вкладка «PI» таблиці шаблону. */
export function useLegacyConvertModal(onDone?: () => void): LegacyConvertModalHandle {
  const [state, setState] = useState<{ readonly target: LegacyConvertTarget; readonly seq: number } | null>(null);
  // Кожне відкриття — свіжий стан діалогу (новий пробний запуск, без позначок попереднього).
  const open = useCallback(
    (target: LegacyConvertTarget) => setState((prev) => ({ target, seq: (prev?.seq ?? 0) + 1 })),
    [],
  );

  const modal =
    state === null ? null : (
      <Suspense fallback={null}>
        <LegacyConvertModal
          key={state.seq}
          scope={state.target.scope}
          wider={state.target.wider ?? null}
          opened
          onClose={() => setState(null)}
          onDone={onDone}
        />
      </Suspense>
    );

  return { open, modal };
}
