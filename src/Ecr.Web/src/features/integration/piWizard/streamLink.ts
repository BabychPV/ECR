/*
 * Варіант A «External calculation»: прив'язка сутності як входу потоку (CalcSubject) — контракт ланки 5
 * (integ-pi-source-wizard). Доки контракт не запушено, майстер не створює сутність з варіантом A (кнопка вимкнена з
 * поясненням), щоб не залишити сутність без зв'язку з потоком.
 */
export const attachToStream: ((calcSubjectId: number, sourceEntityId: number) => Promise<unknown>) | null = null;
