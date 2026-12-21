import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
  type JSX,
  type ReactNode,
} from "react";
import { notifications } from "@mantine/notifications";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { apiFetch } from "@/api/client";
import { queryKeys } from "@/api/queryKeys";
import type { JobStatus } from "@/api/types";
import { jobRefetchInterval, outcomeOf } from "@/features/workflow/jobFollow";
import { notificationCloseButtonProps, showDone } from "@/shared/ui/notify";
import { errorCodeText } from "@/shared/ui/problemText";

/**
 * Tracking of background jobs of the «External calculations» section (sync, period run) — ABOVE the tabs and the drawer.
 *
 * ⛔ Previously the job id lived in the tab state (`keepMounted={false}`): switching tabs or closing the drawer lost the job — an endless
 * spinner, no data refresh, and «Synchronize» became enabled again in the middle of the job. Now the «running» state is taken from the
 * job state ON THE SERVER (`GET /api/v1/jobs/{id}` with polling); locally only the id list is kept, stored in `sessionStorage` (survives
 * page reload too).
 */
export interface TrackOptions {
  readonly subjectId: number;
  /** Short «started» toast (disappears by itself); job progress is shown by the screen, not the toast. */
  readonly queuedText: string;
  readonly doneText: string;
  readonly failedText: string;
  /** Toast for `Cancelled`; without it — `failedText`. */
  readonly cancelledText?: string;
}

/**
 * ✎ all1217-pi-data-flow (human defect 17.12): how long the «started» toast lives. ⛔ Previously the toast spun (`loading`, no
 * `autoClose`) until the job ended — a PI sync takes minutes to an hour, and a «queued» spinner without any number looked like a hang.
 */
export const StartedToastMs = 4000;

interface Tracked extends TrackOptions {
  readonly jobId: string;
}

interface JobTracker {
  track: (key: string, jobId: string, options: TrackOptions) => void;
  /** Whether a job whose key starts with `prefix` is running (`sync:7`, `run:7:`). */
  isRunning: (prefix: string) => boolean;
  /** ✎ integ-pi-sync-b71 (AC-3): id of the job we are tracking under key `key`. */
  jobOf: (key: string) => string | undefined;
}

const Storage = "extcalc-jobs";
const Context = createContext<JobTracker | null>(null);

function restore(): Record<string, Tracked> {
  try {
    const raw = sessionStorage.getItem(Storage);
    return raw === null ? {} : (JSON.parse(raw) as Record<string, Tracked>);
  } catch {
    return {};
  }
}

/** Job state on the server with polling — one cache entry per job (also read by the drawer and the sync progress panel). */
export function useTrackedJob(jobId: string | undefined) {
  return useQuery({
    queryKey: ["job", jobId],
    queryFn: () =>
      apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId ?? "")}`),
    refetchInterval: (query) => jobRefetchInterval(query),
    retry: false,
    enabled: jobId !== undefined,
  });
}

function Watcher({
  trackedKey,
  tracked,
  onFinished,
}: {
  readonly trackedKey: string;
  readonly tracked: Tracked;
  readonly onFinished: (key: string) => void;
}): null {
  const queryClient = useQueryClient();
  const job = useTrackedJob(tracked.jobId);
  const outcome = outcomeOf(job.data?.state, job.isError);
  const reported = useRef(false);

  useEffect(() => {
    if (outcome === "running" || reported.current) return;
    reported.current = true;
    notifications.hide(`extcalc-job-${tracked.jobId}`);
    void queryClient.invalidateQueries({
      queryKey: queryKeys.calcSubjects.subject(tracked.subjectId),
    });
    void queryClient.invalidateQueries({
      queryKey: queryKeys.calcSubjects.list(),
    });
    if (outcome === "succeeded") showDone(tracked.doneText);
    else if (job.data?.state === "Cancelled")
      notifications.show({
        color: "gray",
        message: tracked.cancelledText ?? tracked.failedText,
        closeButtonProps: notificationCloseButtonProps,
      });
    else
      notifications.show({
        color: "statusError",
        message: errorCodeText(job.data?.errorCode, tracked.failedText),
        closeButtonProps: notificationCloseButtonProps,
      });
    onFinished(trackedKey);
  }, [
    outcome,
    job.data?.errorCode,
    job.data?.state,
    queryClient,
    tracked,
    trackedKey,
    onFinished,
  ]);

  return null;
}

export function JobTrackerProvider({
  children,
}: {
  readonly children: ReactNode;
}): JSX.Element {
  const [jobs, setJobs] = useState<Record<string, Tracked>>(restore);

  useEffect(() => {
    try {
      sessionStorage.setItem(Storage, JSON.stringify(jobs));
    } catch {
      /* storage unavailable — tracking lives only in memory */
    }
  }, [jobs]);

  const finish = useCallback(
    (key: string) =>
      setJobs((current) =>
        Object.fromEntries(Object.entries(current).filter(([k]) => k !== key)),
      ),
    [],
  );
  const value = useMemo<JobTracker>(
    () => ({
      track: (key, jobId, options) => {
        notifications.show({
          id: `extcalc-job-${jobId}`,
          message: options.queuedText,
          autoClose: StartedToastMs,
          closeButtonProps: notificationCloseButtonProps,
        });
        setJobs((current) => ({ ...current, [key]: { jobId, ...options } }));
      },
      isRunning: (prefix) =>
        Object.keys(jobs).some((k) => k.startsWith(prefix)),
      jobOf: (key) => jobs[key]?.jobId,
    }),
    [jobs],
  );

  return (
    <Context.Provider value={value}>
      {children}
      {Object.entries(jobs).map(([key, tracked]) => (
        <Watcher
          key={`${key}|${tracked.jobId}`}
          trackedKey={key}
          tracked={tracked}
          onFinished={finish}
        />
      ))}
    </Context.Provider>
  );
}

/**
 * ✎ integ-pi-sync-b71 (AC-3): job state under the key — `Queued` / `Running` while it runs; `undefined` — there is no job or
 * it has finished (then the last result applies). Until the first server response — `Queued`.
 */
export function useTrackedJobState(key: string): ActiveJobState | undefined {
  const jobId = useJobTracker().jobOf(key);
  const job = useTrackedJob(jobId);
  return activeStateOf(jobId !== undefined, job.data?.state, job.isError);
}

/**
 * ✎ all1217-pi-data-flow: id of the job under the key — the current one or the LAST finished one in this screen instance (so the panel
 * can show the summary: done / failure with text / cancelled); `dismiss` hides the summary.
 */
export function useLastTrackedJobId(key: string): readonly [string | undefined, () => void] {
  const current = useJobTracker().jobOf(key);
  const [last, setLast] = useState<string | undefined>(current);
  if (current !== undefined && current !== last) setLast(current);
  const dismiss = useCallback(() => setLast(undefined), []);
  return [current ?? last, dismiss] as const;
}

/** State of the job we are tracking, for the drawer. */
export type ActiveJobState = "Queued" | "Running" | "Unknown";

/** Job state for the drawer from the server response (pure function — for tests). */
export function activeStateOf(
  tracked: boolean,
  state: string | undefined,
  unreadable: boolean,
): ActiveJobState | undefined {
  if (!tracked) return undefined;
  // ✎ review L (LOW): the state request failed — «not read», not «queued».
  if (unreadable) return "Unknown";
  if (state === undefined || state === "Queued") return "Queued";
  return state === "Running" ? "Running" : undefined;
}

export function useJobTracker(): JobTracker {
  const value = useContext(Context);
  if (value === null)
    throw new Error("useJobTracker: немає JobTrackerProvider");
  return value;
}
