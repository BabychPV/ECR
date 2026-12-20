import { useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { SimulationSessionResponse, StartSimulationRequest } from '@/api/types';
import { MeQueryKey } from '@/shared/session/useSession';
import { ReasonModal } from '@/shared/ui/ReasonModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/**
 * Where the simulation session identifier is stored.
 *
 * ⛔ In `sessionStorage`, not in component state: the session must be ended from
 * the application header, while it is started from the security screen - these are different component
 * trees. And not in `localStorage`: the session belongs to this tab and this
 * sign-in, not to the machine.
 *
 * ⚠ The client does not invent the fact of simulation itself - `/me` returns it
 * (`isSimulation`). Here is only the **number** needed to end the session:
 * `DELETE /security/simulation?sessionId=…`.
 */
const SessionKey = 'ecr.simulation.sessionId';

/** Reads the stored session number; `null` - the storage is unavailable or empty. */
function storedSessionId(): string | null {
  try {
    return globalThis.sessionStorage?.getItem(SessionKey) ?? null;
  } catch {
        // Private mode and browser policies make the storage unavailable. This is not
        // a reason to break the screen: without a number the end button simply will not appear.
    return null;
  }
}

/** Remembers or forgets the session number. */
function rememberSession(id: string | null): void {
  try {
    if (id === null) globalThis.sessionStorage?.removeItem(SessionKey);
    else globalThis.sessionStorage?.setItem(SessionKey, id);
  } catch {
        // The same: without storage the simulation works, it will only have to be ended
        // by signing out.
  }
}

/**
 * Start of a "view with someone else's permissions" session (`ФВ-6.16`).
 *
 * ⛔ Before the audit this action was absent from the interface entirely, although the badge "viewing
 * with someone else's permissions" in the header was already being drawn. That is, the system could show a state
 * it could not enter (`A7-39`).
 *
 * ⛔ The session is **read only**: any write under simulation is rejected with
 * `EditDenyReason.SimulationReadOnly`, even with the `Manage` permission (`ФВ-6.16a`).
 * This is not an interface restriction but a server rule.
 *
 * ⚠ The reason is required and is written to the audit IMMEDIATELY, before the profile is issued: without
 * the record, "viewing through their eyes" would become a way to browse someone else's data without a trace.
 */
export function StartSimulationButton({ userId }: { userId: number }): JSX.Element {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [asking, setAsking] = useState(false);

  const start = useMutation({
    mutationFn: (reason: string) =>
      apiFetch<SimulationSessionResponse>('/api/v1/security/simulation', {
        method: 'POST',
        body: JSON.stringify({ subjectUserId: userId, reason } satisfies StartSimulationRequest),
      }),
    onSuccess: async (session) => {
      rememberSession(String(session.sessionId));

            // ⚠ The profile is re-read immediately: it is what turns on the badge in the header and
            // narrows the permissions. Without it the administrator would keep seeing their own buttons.
      await queryClient.invalidateQueries({ queryKey: MeQueryKey });

      setAsking(false);
      showDone(t('security.simulationStarted'));

            // ⚠ To the home page (V-06): the security screen from which we started is usually
            // not visible to the subject - and staying on it would mean immediately showing
            // the refusal page instead of what the subject sees.
      await navigate('/');
    },
    onError: showApiError,
  });

  return (
    <>
      <Button size="xs" variant="subtle" onClick={() => setAsking(true)}>
        {t('security.simulate')}
      </Button>

      <ReasonModal
        opened={asking}
        title={t('security.simulate')}
        label={t('workflow.reason')}
        description={t('security.simulateHint')}
        confirmLabel={t('security.simulate')}
        isPending={start.isPending}
        onConfirm={(reason) => start.mutate(reason)}
        onClose={() => setAsking(false)}
      />
    </>
  );
}

/**
 * Ending one's own simulation session.
 *
 * ⚠ The button lives next to the badge in the header: that is where the user notices that they
 * are viewing with someone else's permissions, and that is where the exit must be. Someone else's session cannot
 * be ended - the server will answer 403, because cutting someone else's session corrupts someone else's audit.
 */
export function EndSimulationButton({
  sessionId: fromProfile,
}: {
    /** The session of this sign-in from `/me` (V-06); `null` - the server did not name it. */
  sessionId?: number | null;
}): JSX.Element | null {
  const queryClient = useQueryClient();

    // ⛔ V-06: the number comes from `/me`, not only from this tab's `sessionStorage`.
    // The session belongs to the sign-in (cookie), so it can be ended from any
    // tab where the banner is shown. The storage remains a fallback.
  const sessionId = fromProfile != null ? String(fromProfile) : storedSessionId();

  const end = useMutation({
    mutationFn: (id: string) =>
      apiFetch(`/api/v1/security/simulation?sessionId=${encodeURIComponent(id)}`, {
        method: 'DELETE',
      }),
    onSuccess: async () => {
      rememberSession(null);
      await queryClient.invalidateQueries({ queryKey: MeQueryKey });
      showDone(t('security.simulationEnded'));
    },
    onError: showApiError,
  });

    // ⛔ Without a session number there is no button: it would be guaranteed to give a refusal.
    // After V-06 this happens only with an old server that does not return the number in `/me`;
    // signing out then remains an honest way to end the session.
  if (sessionId === null) return null;

  return (
    <Button
      size="xs"
      variant="white"
      color="dark"
      loading={end.isPending}
      onClick={() => end.mutate(sessionId)}
    >
      {t('security.simulationEnd')}
    </Button>
  );
}
