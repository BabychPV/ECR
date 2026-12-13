import { useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { abandonSwitchedSession, apiFetch, setSessionUserId } from '@/api/client';
import type { CurrentUserDto } from '@/api/types';

/**
 * Профіль поточного користувача з ефективними правами.
 *
 * ⚠ Права беруться з `/me` і враховуються **до** показу кнопки: користувач не
 * має тиснути те, що все одно дасть 403. Це не заміна серверній перевірці —
 * та лишається єдиним рішенням; це відсутність кнопок, які не працюють.
 *
 * ⛔ Форма — **згенерований** тип, а не власний `interface`. До аудиту
 * (`A7-05`) тут стояло `displayName`, а сервер віддавав `userName`: у шапці
 * не показувалося нічого, і `tsc` був зелений.
 */
export type MeDto = CurrentUserDto;

/** Ключ запиту профілю. */
export const MeQueryKey = ['me'] as const;

/**
 * Користувач, якого ця вкладка вже бачила в `/me` (AN-108 / S2-05).
 *
 * ⛔ Другий рубіж після `sessionChannel`: якщо сповіщення не дійшло, а `/me` раптом відповідає ІНШИМ користувачем
 * (cookie підмінив вхід у сусідній вкладці), вкладка покидає сеанс так само — до того, як автозбереження
 * відправить утримані правки попереднього користувача під новим cookie. Легальна зміна користувача у вкладці
 * завжди йде через повне перезавантаження (вихід, `401` → вхід) — а з ним і новий кеш запитів, тож пам'ять
 * прив'язана до кешу (`QueryClient`), а не до модуля.
 */
const seenUserIds = new WeakMap<QueryClient, number>();

/** Звіряє користувача `/me` з тим, кого цей кеш уже бачив; повертає профіль без змін. */
export function checkSessionUser(client: QueryClient, me: CurrentUserDto): CurrentUserDto {
  const seen = seenUserIds.get(client);
  if (seen !== undefined && me.userId !== seen) {
    abandonSwitchedSession();
    return me;
  }
  seenUserIds.set(client, me.userId);
  // AN-108 / S2-05: небезпечні запити вкладки несуть цей id (`X-Ecr-User`) — сервер звірить його з cookie.
  setSessionUserId(me.userId);
  return me;
}

/** Читає профіль поточного користувача. */
export function useSession() {
  const client = useQueryClient();

  return useQuery({
    queryKey: MeQueryKey,
    queryFn: async () => checkSessionUser(client, await apiFetch<CurrentUserDto>('/api/v1/me')),

    // ⚠ Профіль НЕ кешується надовго (30 с): зміна ролей робить сесію недійсною
    // негайно (SecurityStamp), і показувати кнопки за старим профілем
    // означало б обіцяти дію, яку сервер уже не виконає.
    // ✎ fx-b48-meds AC-1: 30 с, а не 0 — застосунок має 74 споживачі профілю, і КОЖЕН, що монтується після правки (діалог, панель),
    // читав `/me` заново: на коміт комірки це був зайвий запит. Зміна ролей все одно обривається сервером (`401`) на найближчому запиті.
    staleTime: 30_000,
    // L9-05: один повтор для транзиєнтного збою `/me` (502/503 після MSI, обрив VPN). Справжній `401` обробляє
    // `apiFetch` сам, повтор його не ховає.
    // Уточнення за незалежною перевіркою: на справжньому `401` `apiFetch` (client.ts ~543) робить
    // `redirectToLogin` і ще кидає `EcrApiError(401)`, тож `retry: 1` теоретично дасть один зайвий
    // `GET /me` до розвантаження сторінки. Шкоди нема: редірект ідемпотентний.
    retry: 1,
  });
}

/** Чи має користувач право. */
export function can(me: CurrentUserDto | undefined, permission: string): boolean {
  return me?.permissions.includes(permission) ?? false;
}
