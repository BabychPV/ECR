import { isAllowed } from './transitions';

/**
 * Чи правиться аркуш у цьому стані — окремим модулем, а не з `SheetActions` (✎ debt-1110, бюджет D-132):
 * `DocumentPage` бере лише ці два правила, а статичний імпорт `SheetActions` тягнув у чанк маршруту всю модель дій
 * аркуша (~8.5 КБ сирого коду), хоча саму панель дій сторінка вантажить ліниво. `SheetActions` реекспортує їх.
 */

/** Чи має аркуш у цьому стані бути доступним для правки. */
export function isEditable(state: string): boolean {
  // Подане і затверджене не редагується: щоб змінити числа, аркуш повертають
  // у роботу окремою дією з причиною (`ФВ-5.20a`).
  return !isAllowed('approve', state) && !isAllowed('reopen', state);
}

/**
 * Чи рішення щодо аркуша (Approve/Reject) у цьому стані знає лише СЕРВЕР (маршрут, крок, роль, грант) —
 * `GET …/approver-edit`. ✎ P-1201-SUBMIT-LOCK: правити подане не може ніхто (D-442 скасовано).
 */
export function editsDeferToServer(state: string): boolean {
  return state === 'Submitted';
}
