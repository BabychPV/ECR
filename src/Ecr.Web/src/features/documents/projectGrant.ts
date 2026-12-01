import type { MeDto } from '@/shared/session/useSession';
import { meetsGrant, type GrantLevelName } from '@/features/workflow/grantLevels';

/*
 * Перевірка гранта на проєкт — окремо від `BusinessKeyChangeAction.tsx` (D-132): адміністративні сторінки
 * (`PeriodsPage`, погодження перерахунку) беруть лише її, а модуль дії тягнув за собою весь `SheetActions`.
 * `BusinessKeyChangeAction.tsx` реекспортує функцію — наявні імпорти не змінюються.
 */

/**
 * Чи має користувач на проєкт грант щонайменше `required` — дзеркало
 * `profile.LevelFor(ResourceKind.Project, id) < required` на сервері.
 * Заборона виграє на будь-якому рівні (ФВ-6.6).
 */
export function hasProjectGrant(
  me: MeDto | undefined,
  projectId: number,
  required: GrantLevelName,
): boolean {
  if (me === undefined) return false;

  const key = `Project:${String(projectId)}`;
  if ((me.denies ?? []).includes(key)) return false;

  const level = (me.grants ?? {})[key] as GrantLevelName | undefined;
  return level !== undefined && meetsGrant(level, required);
}

/**
 * ✎ P-1129-ACCESS: те саме для дії над КОНКРЕТНИМ документом — дзеркало `AccessProfile.ProjectLevelForDocument`: у режимі
 * власника ролі діють лише у власному документі або з `Document.ViewAll` (`myAccess` картки — рішення сервера); виконавцеві
 * роль на проєкт у чужому документі нічого не дає. Legacy — рівно `hasProjectGrant`.
 */
export function hasDocumentGrant(
  me: MeDto | undefined,
  document: { readonly projectId: number; readonly documentAccessMode?: string | null; readonly myAccess?: string | null },
  required: GrantLevelName,
): boolean {
  return roleGrantsApply(document) && hasProjectGrant(me, document.projectId, required);
}

/** Чи діють рольові гранти людини в цьому документі (за карткою). */
export function roleGrantsApply(document: {
  readonly documentAccessMode?: string | null;
  readonly myAccess?: string | null;
}): boolean {
  return document.documentAccessMode !== 'OwnerScoped' || document.myAccess === 'Owner' || document.myAccess === 'ViewAll';
}
