import { createElement } from 'react';
import { notifications } from '@mantine/notifications';
import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps, showApiError } from '@/shared/ui/notify';
import { logSuppressedDetail, problemText } from '@/shared/ui/problemText';

/**
 * Keys of the publication problem list items (`publish.problem.*`) - exactly those
 * that the server produces (`MethodologyPublishChecks`, `PublishMethodologyHandler`).
 *
 * ⚠ The list is closed on purpose: an unknown key (the server is newer than the client) is not
 * shown as a raw `⟦…⟧` key but simply drops out of the list - the refusal title
 * and the count ("N problems") remain in the toast anyway.
 */
export const PublishProblemKeys = [
  'publish.problem.constantNotNumber',
  'publish.problem.constantNoText',
  'publish.problem.categoryLabelInExpression',
  'publish.problem.textConstantInArithmetic',
  'publish.problem.numberReturnsText',
  'publish.problem.textReturnsNumber',
  'publish.problem.textOutput',
  'publish.problem.importNoVersion',
  'publish.problem.libraryHasRules',
  'publish.problem.ambiguousReference',
    // HSE301 L: closure of library formulas (`!Code` into an imported methodology).
  'publish.problem.formulaNotFound',
  'publish.problem.importCycle',
  'publish.problem.importModeMismatch',
  'publish.problem.rowScopeReferencesLibrarySubstance',
    // RC5: a formula deeper than the calculation limit (96 levels) - a refusal with an explanation instead of #BUDGET.
  'publish.problem.formulaTooDeep',
    // L-2: the constant category rule (`calc.CategoryRule`) - the expression does not parse, refers to
    // something missing, returns a non-text value.
  'publish.problem.categoryRuleInvalid',
  'publish.problem.categoryRuleNotText',
  'publish.problem.categoryRuleUnknownConstant',
  'publish.problem.categoryRuleBadFormula',
  'publish.problem.headerInFormula',
] as const;

type PublishProblemKey = (typeof PublishProblemKeys)[number];

/** One list item as the server returns it in the `problems` field. */
interface PublishProblemItem {
  readonly messageKey: string;
  readonly args?: Record<string, string>;
}

function isKnownKey(key: string): key is PublishProblemKey {
  return (PublishProblemKeys as readonly string[]).includes(key);
}

function itemsOf(error: unknown): PublishProblemItem[] {
  if (!(error instanceof EcrApiError)) {
    return [];
  }

    // ⚠ Extensions arrive both at the root of problem+json and in `extensions2`
    // (`ExceptionHandlingMiddleware`): take what is there.
  const raw =
    error.problem.extensions2?.['problems'] ?? (error.problem as unknown as Record<string, unknown>)['problems'];

  return Array.isArray(raw) ? (raw as PublishProblemItem[]) : [];
}

/**
 * Translated items of the publication problem list (F-15/B-12, fourth UX round).
 *
 * ⛔ Until then the list traveled as one Ukrainian sentence in `detail`, which the client
 * cannot show in the interface language - and the person saw only "The version
 * failed pre-publication checks ({count} problems)" without a single formula name.
 */
export function publishProblemLines(error: unknown): string[] {
  const lines: string[] = [];

  for (const problem of itemsOf(error)) {
    const key = problem.messageKey;
    if (isKnownKey(key)) {
      lines.push(t(key, problem.args ?? {}));
    }
  }

  return lines;
}

/**
 * Shows the publication refusal: the title/detail - as `showApiError`, and under it
 * the list of specific problems, when the server sent it.
 */
export function showPublishError(error: unknown): void {
  const lines = publishProblemLines(error);

  if (lines.length === 0) {
    showApiError(error);
    return;
  }

  const shown = problemText(error);
  logSuppressedDetail(shown);

  notifications.show({
    color: 'statusError',
    autoClose: false,
    title: shown.detail ?? shown.title,
    message: createElement(
      'div',
      null,
      createElement('div', null, t('publish.problemsTitle')),
      createElement(
        'ul',
        { style: { margin: 0, paddingInlineStart: '1.25rem' } },
        lines.map((line, index) => createElement('li', { key: index }, line)),
      ),
    ),
    closeButtonProps: notificationCloseButtonProps,
  });
}
