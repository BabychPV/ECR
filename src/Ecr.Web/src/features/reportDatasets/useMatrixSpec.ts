import { useCallback, useDeferredValue, useEffect, useState } from 'react';

/**
 * Опис, з якого малюється матриця. Набір тексту в полях малює матрицю з відкладеного опису (вона важка: рядок на
 * колонку), а ось разова дія — Delete, вставка, зняття приєднання, колонка — має бути видна одразу, а не через ~0,5 с
 * відкладеного малювання зі старим станом. `markUrgent` викликають разом із такою зміною: до наступного малювання матриця
 * бере СВІЖИЙ опис, щойно відкладене значення наздогнало його — знову відкладене.
 */
export function useMatrixSpec<T>(spec: T): { readonly matrixSpec: T; readonly markUrgent: () => void } {
  const deferred = useDeferredValue(spec);
  const [urgent, setUrgent] = useState(false);
  useEffect(() => {
    if (urgent && deferred === spec) {
      setUrgent(false);
    }
  });
  const markUrgent = useCallback(() => setUrgent(true), []);
  return { matrixSpec: urgent ? spec : deferred, markUrgent };
}
