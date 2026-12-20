import { Alert, List, Text } from '@mantine/core';
import type { DiagnosticInfo } from '@/api/types';
import { localizedMessage } from '@/features/expressions/markers';
import { t } from '@/shared/i18n';
import { errorCodeText } from '@/shared/ui/problemText';

// ⚠ The refusal parsing lives separately (`publishProblemsOf.ts`, budget `D-132`): the version page calls it in
// the publication `onError`, while the block below is loaded only when there is something to show. The re-export is so that
// existing imports do not change.
export { publishProblemsOf } from './publishProblemsOf';

/**
 * The text of one problem in the interface language.
 *
 * ⚠ With a key — by the key and substitutions (as in the expression editor). Without a key
 * (types, units, cycle — `Q-303`) the raw `message` is written by the developer in
 * Ukrainian, so the catalog code heading goes first, and the raw text —
 * only when the catalog does not know this code.
 */
export function publishProblemText(problem: DiagnosticInfo): string {
  if (problem.messageKey !== null && problem.messageKey !== undefined) {
    return localizedMessage(problem);
  }

  return errorCodeText(problem.code, problem.message);
}

interface PublishProblemsAlertProps {
  readonly problems: readonly DiagnosticInfo[];
  readonly onClose: () => void;
}

/** The "version not published" block with the problem list: the code and reason in each row. */
export function PublishProblemsAlert({ problems, onClose }: PublishProblemsAlertProps) {
  return (
    <Alert
      color="statusError"
      title={t('version.publishProblems', { count: problems.length })}
      withCloseButton
      onClose={onClose}
      role="alert"
    >
      <List spacing="xs" size="sm">
        {problems.map((problem, index) => (
          <List.Item key={`${problem.code}-${String(index)}`}>
            <Text span fw={600}>
              {problem.code}
            </Text>{' '}
            {publishProblemText(problem)}
          </List.Item>
        ))}
      </List>
    </Alert>
  );
}
