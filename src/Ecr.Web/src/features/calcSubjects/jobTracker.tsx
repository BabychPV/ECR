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
 * Стеження за фоновими задачами розділу «Зовнішні розрахунки» (синхронізація, прогін періоду) — НАД вкладками й шторкою.
 *
 * ⛔ Раніше id задачі жив у стані вкладки (`keepMounted={false}`): перемикання вкладки чи закриття шторки губило задачу — спінер
 * без кінця, без оновлення даних, а «Синхронізувати» знову вмикалась посеред задачі. Тепер стан «іде» береться зі стану
 * задачі НА СЕРВЕРІ (`GET /api/v1/jobs/{id}` з опитуванням); локально лише перелік id, збережений у `sessionStorage` (переживає
 * і перезавантаження сторінки).
 */
export interface TrackOptions {
  readonly subjectId: number;
  /** Короткий тост «запущено» (зникає сам); хід задачі показує екран, а не тост. */
  readonly queuedText: string;
  readonly doneText: string;
  readonly failedText: string;
  /** Тост для `Cancelled`; без нього — `failedText`. */
  readonly cancelledText?: string;
}

/**
 * ✎ all1217-pi-data-flow (дефект людини 17.12): скільки живе тост «запущено». ⛔ Раніше тост крутився (`loading`, без
 * `autoClose`) до кінця задачі — синк PI іде від хвилин до години, і спінер «у черзі» без жодного числа читався як зависання.
 */
export const StartedToastMs = 4000;

interface Tracked extends TrackOptions {
  readonly jobId: string;
}

interface JobTracker {
  track: (key: string, jobId: string, options: TrackOptions) => void;
  /** Чи іде задача, ключ якої починається з `prefix` (`sync:7`, `run:7:`). */
  isRunning: (prefix: string) => boolean;
  /** ✎ integ-pi-sync-b71 (AC-3): id задачі, за якою стежимо під ключем `key`. */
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

/** Стан задачі на сервері з опитуванням — один запис кешу на задачу (його ж читає шторка і панель ходу синку). */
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
      /* сховище недоступне — стеження живе лише в памʼяті */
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
 * ✎ integ-pi-sync-b71 (AC-3): стан задачі під ключем — `Queued` / `Running`, поки вона йде; `undefined` — задачі немає або
 * вона завершилась (тоді діє останній результат). До першої відповіді сервера — `Queued`.
 */
export function useTrackedJobState(key: string): ActiveJobState | undefined {
  const jobId = useJobTracker().jobOf(key);
  const job = useTrackedJob(jobId);
  return activeStateOf(jobId !== undefined, job.data?.state, job.isError);
}

/**
 * ✎ all1217-pi-data-flow: id задачі під ключем — поточної або ОСТАННЬОЇ завершеної в цьому екземплярі екрана (щоб панель
 * показала підсумок: виконано / збій з текстом / скасовано); `dismiss` ховає підсумок.
 */
export function useLastTrackedJobId(key: string): readonly [string | undefined, () => void] {
  const current = useJobTracker().jobOf(key);
  const [last, setLast] = useState<string | undefined>(current);
  if (current !== undefined && current !== last) setLast(current);
  const dismiss = useCallback(() => setLast(undefined), []);
  return [current ?? last, dismiss] as const;
}

/** Стан задачі, за якою стежимо, для шторки. */
export type ActiveJobState = "Queued" | "Running" | "Unknown";

/** Стан задачі для шторки з відповіді сервера (чиста функція — під тест). */
export function activeStateOf(
  tracked: boolean,
  state: string | undefined,
  unreadable: boolean,
): ActiveJobState | undefined {
  if (!tracked) return undefined;
  // ✎ огляд L (LOW): запит стану впав — «не прочитано», а не «у черзі».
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
