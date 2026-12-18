import { useEffect, type JSX } from 'react';
import type { BindingTarget } from './bindingModel';
import { useBindingModal } from './useBindingModal';

export interface GridBindingRequest {
  readonly target: BindingTarget;
  /** Номер натискання: кожне відкриває діалог заново (інша комірка — свіжа форма). */
  readonly seq: number;
}

/**
 * ✎ D-603: «Прив'язати до PI…» з сітки документа — хост `useBindingModal` для `DocumentGrid`.
 *
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): сітка вантажить цей модуль `lazy` лише після першого натискання;
 * у чанку сітки немає ні `useBindingModal` (з переліком залежностей діалогу для попереднього завантаження), ні діалогу.
 */
export default function GridBindingHost({
  request,
  onSaved,
}: {
  readonly request: GridBindingRequest;
  readonly onSaved: () => void;
}): JSX.Element | null {
  const binding = useBindingModal({ onSaved });
  const { open } = binding;
  const { target, seq } = request;

  useEffect(() => {
    open(target);
    // `seq` — нове натискання тієї самої комірки теж відкриває діалог.
  }, [open, target, seq]);

  return <>{binding.modal}</>;
}
