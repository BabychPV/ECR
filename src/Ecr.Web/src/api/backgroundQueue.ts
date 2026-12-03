/**
 * ✎ login-docopen-speed (AC-4): черга ФОНОВИХ читань — не більше `MaxInFlight` одночасно.
 *
 * Чому: браузер тримає ≤ 6 з'єднань HTTP/1.1 на хост. Річний документ (20 аркушів) на відкритті слав 20 запитів
 * `submission-target` (стани вкладок) разом із двома важкими `calculation-issues` — усі шість з'єднань зайняті, а
 * критичний ланцюг (перелік довідників → записи довідників → комірки) стояв у черзі браузера 17–18 с. Фонові читання
 * йдуть через цю чергу: два слоти фону, решта з'єднань вільна для того, що блокує малювання сітки.
 *
 * ⚠ Черга лише для того, що НЕ блокує перший екран (стани неактивних вкладок). Активний аркуш і все, від чого залежить
 * сітка, її не проходять.
 */
export const BackgroundMaxInFlight = 2;

const waiting: (() => void)[] = [];
let inFlight = 0;

function release(): void {
  const next = waiting.shift();
  // Слот передається наступному напряму (без проміжку, у який інший виклик побачив би вільне місце).
  if (next !== undefined) next();
  else inFlight -= 1;
}

/** Виконує `task`, коли є вільний фоновий слот (FIFO); помилка `task` слот звільняє. */
export async function runInBackground<T>(task: () => Promise<T>): Promise<T> {
  if (inFlight >= BackgroundMaxInFlight) {
    await new Promise<void>((resolve) => waiting.push(resolve));
  } else {
    inFlight += 1;
  }
  try {
    return await task();
  } finally {
    release();
  }
}

/** Лише для тестів: скинути чергу між кейсами. */
export function resetBackgroundQueueForTests(): void {
  waiting.length = 0;
  inFlight = 0;
}
