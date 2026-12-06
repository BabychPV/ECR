import { EcrApiError } from '@/api/client';
import { problemText } from './problemText';

/**
 * Відмова сервера, яку показують БІЛЯ ПОЛЯ форми, а не тостом (AC-2 картки `integ-fx-ui-dialogs-fields`; тестер
 * 06.12: «помилки лише тостом після Save, тост перекриває підпис» — B-03, C-03, C-05).
 *
 * ⚠ Лише відмови про ВВЕДЕНЕ (`400`, `409`, `422`): «немає права», збій мережі чи `500` до поля не належать і
 * лишаються тостом (`showApiError`). `field` — розширення відповіді `field` (так сервер називає хибне поле:
 * `DataSourceHandlers`, `GasCompositionService`…), `null` — сервер поля не назвав; форма тоді ставить текст під
 * головне поле.
 */
export interface FieldProblem {
  readonly field: string | null;
  readonly message: string;

  /** Стабільний код відмови (`ECR-PWD-0422`…): форма за ним вирішує, під яке поле, коли сервер поля не назвав. */
  readonly code: string;

  /** Ключ каталогу відмови (`err.ECR-USR-0422.emailInvalid`…) — точніша адреса поля, ніж код; `null` — немає. */
  readonly messageKey: string | null;
}

export function fieldProblem(error: unknown): FieldProblem | null {
  if (!(error instanceof EcrApiError)) return null;
  const { status } = error.problem;
  if (status !== 400 && status !== 409 && status !== 422) return null;

  const shown = problemText(error);
  const field = error.problem.extensions2?.['field'];
  const key = error.problem.extensions2?.['messageKey'];

  return {
    field: typeof field === 'string' && field.length > 0 ? field : null,
    message: shown.detail ?? shown.title,
    code: error.problem.errorCode,
    messageKey: typeof key === 'string' && key.length > 0 ? key : null,
  };
}
