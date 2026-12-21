import { useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Stack, Table, Text } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { SimulationResultDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';

/**
 * Running the golden set straight from the editor (`FR-9.15a`, `FR-13.7`).
 *
 * ⛔ Before this, "matched or not" could be seen only by TRYING
 * to publish: the comparison with expected numbers lived in a private method
 * inside publication. A "no write" run ran the same tests and stayed silent
 * about the result — it showed the numbers and the difference from the current version, but not the
 * one thing it is opened for.
 *
 * ⚠ The run writes nothing: neither to `calc.CalculationResult` nor to the history
 * of runs. Otherwise every press of "Run" would clutter the journal from which
 * the numbers are restored, and the question "by which run was this report computed" would get
 * answers nobody launched.
 */
interface TestCaseRunnerProps {
  /** Methodology whose tests we run. */
  readonly methodologyId: number;
  /** Methodology version. */
  readonly methodologyVersionId: number;
  /** Period on whose data we run. */
  readonly periodKey: number;
}

/** Run button and verdicts of the golden set. */
export function TestCaseRunner(props: TestCaseRunnerProps): JSX.Element {
  const { methodologyId, methodologyVersionId, periodKey } = props;
  const [result, setResult] = useState<SimulationResultDto | null>(null);

  const run = useMutation({
    mutationFn: () =>
      apiFetch<SimulationResultDto>(`/api/v1/methodologies/${String(methodologyId)}/simulate`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ methodologyVersionId, periodKey }),
      }),
    onSuccess: setResult,
    onError: showApiError,
  });

  return (
    <Stack gap="sm">
      <Group gap="sm">
        <Button onClick={() => run.mutate()} loading={run.isPending}>
          {t('expressions.runTests')}
        </Button>

        {result !== null && <Verdict result={result} />}
      </Group>

      {result !== null && result.testCases.length === 0 && (
        // ⛔ "No tests" does NOT mean "all is well". Publishing without a green
        // set is forbidden (`FR-9.12`), and silent emptiness here would read
        // as success — exactly until the publication is refused.
        <Alert color="statusWarning" title={t('expressions.noTestCases')}>
          {t('expressions.noTestCasesHint')}
        </Alert>
      )}

      {result !== null && isRedBecauseEmpty(result) && (
        // B54: the set is red although no case diverged: none has expected values. Without a hint
        // a red badge next to all-green rows looks like an interface error.
        <Alert color="statusWarning">{t('expressions.noExpectationsHint')}</Alert>
      )}

      {result !== null && result.testCases.length > 0 && <Verdicts result={result} />}
    </Stack>
  );
}

/** The set is red while every case individually is green — the only cause: nothing is expected (B21/B54). */
function isRedBecauseEmpty(result: SimulationResultDto): boolean {
  return !result.isGreen && result.testCases.length > 0 && result.testCases.every((verdict) => verdict.isGreen);
}

function Verdict({ result }: { readonly result: SimulationResultDto }): JSX.Element {
  return (
    <Badge color={result.isGreen ? 'green' : 'statusError'}>
      {result.isGreen ? t('expressions.testsGreen') : t('expressions.testsRed')}
    </Badge>
  );
}

/**
 * List of tests with discrepancies.
 *
 * ⚠ A discrepancy shows BOTH numbers and the tolerance. "Test failed" without them
 * means the methodologist opens the expression and guesses which way the error goes.
 */
function Verdicts({ result }: { readonly result: SimulationResultDto }): JSX.Element {
  return (
    <Table striped withTableBorder>
      <Table.Thead>
        <Table.Tr>
          <Table.Th>{t('expressions.testCase')}</Table.Th>
          <Table.Th>{t('expressions.testOutput')}</Table.Th>
          <Table.Th>{t('expressions.testActual')}</Table.Th>
          <Table.Th>{t('expressions.testExpected')}</Table.Th>
          <Table.Th>{t('expressions.testTolerance')}</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {result.testCases.map((verdict) =>
          verdict.mismatches.length === 0 ? (
            <Table.Tr key={verdict.code}>
              <Table.Td>{verdict.code}</Table.Td>
              <Table.Td colSpan={4}>
                {/* ⛔ B21: the color comes from the server's verdict, not from the length of the list
                    of discrepancies: "no discrepancies" and "green" are different statements. */}
                {verdict.isGreen ? (
                  <Badge color="statusSuccess">{t('expressions.testsGreen')}</Badge>
                ) : (
                  <Badge color="statusError">{t('expressions.testsRed')}</Badge>
                )}
              </Table.Td>
            </Table.Tr>
          ) : (
            verdict.mismatches.map((mismatch) => (
              <Table.Tr key={`${verdict.code}-${mismatch.outputCode}`}>
                <Table.Td>{verdict.code}</Table.Td>
                <Table.Td>{mismatch.outputCode}</Table.Td>
                <Table.Td>
                  {/* ⛔ A missing output is not an empty cell but a named
                      absence: a methodology that stopped computing
                      a declared output would otherwise look like "almost matched". */}
                  {mismatch.actual === null ? (
                    <Text span c="statusError">
                      {t('expressions.testMissing')}
                    </Text>
                  ) : (
                    mismatch.actual
                  )}
                </Table.Td>
                <Table.Td>{mismatch.expected}</Table.Td>
                <Table.Td>{mismatch.tolerance}</Table.Td>
              </Table.Tr>
            ))
          ),
        )}
      </Table.Tbody>
    </Table>
  );
}
