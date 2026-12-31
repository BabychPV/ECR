import { followMovingReads, readAnewIfChanged } from '@/shared/polling/movingReads';
import { randomJittered } from '@/shared/polling/pollBackoff';
import { MutationCache, QueryClient } from '@tanstack/react-query';
import { MyTasksQueryKey } from '@/features/jobs/myTasksKey';
import { applySliceCachePolicy } from '@/features/grid/sliceCachePolicy';
import { showApiError } from '@/shared/ui/notify';

/** Пауза перед повтором запиту: `Retry-After` сервера або 1 с, 2 с… (не більше 30 с), ±20 %. */
export function queryRetryDelayMs(failureCount: number, error: unknown, random: () => number = Math.random): number {
  const advised = (error as { problem?: { retryAfterSeconds?: number } })?.problem?.retryAfterSeconds;
  const base = advised !== undefined && advised > 0 ? advised * 1000 : 1000 * 2 ** failureCount;

  return randomJittered(Math.min(base, 30_000), 0.2, random);
}

/** What `202` leaves: the id of the job (`apiEnqueue`). */
function isAcceptedJob(data: unknown): boolean {
  return typeof (data as { jobId?: unknown } | null | undefined)?.jobId === 'string';
}

/**
 * Кеш запитів застосунку і страхувальна сітка під ВСІ зміни (`UI-00`).
 *
 * ⛔ Що саме стереже `MutationCache.onError`. Дія, яка не вдалася і про яку
 * нікому не сказали, — найдорожчий різновид дефекту в цій системі: оператор
 * натиснув «Подати», сервер відмовив (період закрито, маршрут не містить його
 * ролі), екран не змінився — і людина впевнена, що звіт подано. Наступний, хто
 * про це дізнається, — інспектор.
 *
 * ⛔ Сітка мовчить, коли зміна обробляє відмову сама. Інакше кожна показувала б
 * ДВА тости на одну відмову — а це гірше за відсутність сітки: подвоєне
 * сповіщення привчає закривати його не читаючи.
 *
 * ⛔ **Обробити відмову можна ДВОМА способами, і перша редакція знала лише
 * один.** Коли сітку заводили, всі 80 викликів `useMutation(` мали власний
 * `onError`, і ознакою було взято саме його. Уже наступного дня зʼявився 81-й
 * — `useDeleteRegistryEntry` (`features/registries/api.ts`), — який `onError`
 * НЕ має навмисно: `ECR-REG-0409` там читає сам діалог
 * (`RegistriesPage.tsx:98`, `:387`) і пояснює, що на запис посилаються дані й
 * треба закрити його датою. Сітка чесно виконала правило — і дала другий тост
 * поверх пояснення, тобто зробила рівно те, від чого мала стерегти.
 *
 * ⚠ Тому ознак тепер дві: оголошений `onError` **або** `meta.handled`. Прапорець
 * свідомо лишається ВИНЯТКОМ, а не загальним правилом: проставляти його у 80
 * місцях означало б тримати інваріант на дисципліні, а забути його в новому
 * місці — це зайвий тост, тобто помилка в безпечний бік. Забути `onError` без
 * сітки — німа відмова, помилка в небезпечний.
 */
export function createQueryClient(): QueryClient {
  const client = new QueryClient({
    mutationCache: new MutationCache({
      // F412: a job the server has just accepted is in «My tasks» at once; the panel itself asks once in half a minute while nothing runs.
      onSuccess: (data) => {
        if (isAcceptedJob(data)) void client.invalidateQueries({ queryKey: MyTasksQueryKey });
      },
      onError: (error, _variables, _context, mutation) => {
        readAnewIfChanged(error);
        /*
         * ⚠ Дві ознаки «відмову вже показано», і друга додана не заради
         * симетрії: зміна може обробляти помилку не колбеком, а в рендері —
         * читаючи `mutation.error`. Ззовні такий випадок не відрізнити від
         * німого, тож він оголошується явно.
         */
        if (mutation.options.onError !== undefined) return;
        if (mutation.meta?.['handled'] === true) return;

        showApiError(error);
      },
    }),
    defaultOptions: {
      queries: {
        // Дані звітності змінюються рідко, але помилково показати застаріле — дорого
        staleTime: 30_000,
        retry: (failureCount, error) => {
          // Не повторювати 4xx: 403 і 422 повторення не виправить
          const status = (error as { problem?: { status: number } })?.problem?.status;
          if (status !== undefined && status >= 400 && status < 500) return false;
          return failureCount < 2;
        },
        // PERF-08: повтор після 5xx — зі зростаючою паузою, розкидом ±20 % і повагою до `Retry-After`: тисяча вкладок,
        // що отримали 5xx в одну секунду, інакше повторюють удруге в одну секунду, а потім ще раз.
        retryDelay: queryRetryDelayMs,
      },
    },
  });

  /**
   * Політика кешу для зрізів таблиць (`CL-02`, `DIRECTIVE-14-ARCH.md` §3.5).
   *
   * ⛔ `refetchOnWindowFocus` за замовчуванням увімкнений, і на цьому екрані він
   * коштує дорожче, ніж будь-де: оператор звіряє числа з Excel, повертається до
   * вкладки через 31 с — і КОЖЕН змонтований зріз (до 91 на аркуші)
   * перезапитується одночасно найважчим запитом системи. За ті 31 с у
   * документі, який він сам і тримає відкритим, не змінилося нічого.
   *
   * ⚠ `staleTime` 5 хв замість глобальних 30 с — про те саме: зріз змінюють
   * рівно три події (власне збереження, імпорт, перерахунок), і кожна з них уже
   * ЯВНО інвалідує кеш (`sliceCache.ts`). Час тут нічого не стереже.
   *
   * ⚠ `setQueryDefaults`, а не опції в `useQuery`: `DocumentGrid.tsx` у цьому
   * пакеті недоторканний (рядок плану `D14-12`), а дефолти за префіксом ключа —
   * штатний механізм TanStack Query і діють на всі зрізи одразу, включно з тими,
   * що з'являться пізніше.
   */
  applySliceCachePolicy(client);

  // F380: the `409` of a project that is being moved passes by itself and is waited out; `retry` above goes on refusing every other 4xx.
  // ⚠ What reads the page anew knows the grid, so it is no part of the entry chunk; if it does not come (a new release), all is read.
  followMovingReads(client, async (over) => {
    const after = await import('@/features/documents/afterMove').catch(() => null);
    await (after === null ? client.invalidateQueries({ predicate: (query) => !over.held(query) }) : after.readAfterMove(client, over));
  });

  return client;
}
