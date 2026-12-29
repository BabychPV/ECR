import { apiFetch } from '@/api/client';
import type {
  ExpressionDialect,
  ExpressionMetadataDto,
  ExpressionValidationDto,
  ValidateExpressionBody,
} from '@/api/types';

/** Where the expression lives — determines how fully it can be validated. */
export interface ExpressionPlacement {
  /** Template version; without it only the syntax is checked. */
  readonly templateVersionId?: number | undefined;
  /** Methodology version — the source of `CST.`, `!`, `@`. */
  readonly methodologyVersionId?: number | undefined;
  /** The table the expression lives in. */
  readonly tableDefId?: number | undefined;
  /** Formula row; `null` for column-level formulas. */
  readonly rowKey?: string | undefined;
  /** Column — for the `{Month}` substitution. */
  readonly columnDefId?: number | undefined;
  /** A validation rule: it may read a methodology's results, a formula may not. */
  readonly isRule?: boolean | undefined;
}

/**
 * Validates the expression on the server.
 *
 * ⛔ Validation is done by the SERVER, not the client. `shared/formula/evaluate.ts` has
 * its own evaluator, and the temptation to validate with it is great — but it can only do
 * arithmetic on literals: it knows neither the template structure, nor column types,
 * nor units. Validating with it would mean showing green where publishing
 * would refuse — exactly what the editor must not allow.
 */
export function validateExpression(
  expression: string,
  dialect: ExpressionDialect,
  placement: ExpressionPlacement,
  signal?: AbortSignal,
): Promise<ExpressionValidationDto> {
  const body: ValidateExpressionBody = {
    expression,
    dialect,
    templateVersionId: placement.templateVersionId ?? null,
    tableDefId: placement.tableDefId ?? null,
    rowKey: placement.rowKey ?? null,
    columnDefId: placement.columnDefId ?? null,
    isRule: placement.isRule ?? false,
  };

  return apiFetch<ExpressionValidationDto>('/api/v1/expressions/validate', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
    ...(signal === undefined ? {} : { signal }),
  });
}

/** The language composition: dialect functions and context symbols. */
export function expressionMetadata(
  dialect: ExpressionDialect,
  placement: ExpressionPlacement,
): Promise<ExpressionMetadataDto> {
  const query = new URLSearchParams({ dialect });

  if (placement.templateVersionId !== undefined) {
    query.set('templateVersionId', String(placement.templateVersionId));
  }

  if (placement.methodologyVersionId !== undefined) {
    query.set('methodologyVersionId', String(placement.methodologyVersionId));
  }

  return apiFetch<ExpressionMetadataDto>(`/api/v1/expressions/metadata?${query.toString()}`);
}
