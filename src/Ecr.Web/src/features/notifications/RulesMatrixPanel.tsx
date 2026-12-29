import { useEffect, useRef, useState, type JSX } from 'react';
import {
  Alert,
  Button,
  Checkbox,
  Group,
  ScrollArea,
  Select,
  Skeleton,
  Stack,
  Table,
  Text,
} from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  getNotificationRules,
  listNotificationChannels,
  NotificationChannelsKey,
  NotificationRulesKey,
  replaceNotificationRules,
  type NotificationChannel,
  type NotificationRule,
  type NotificationRuleMatrix,
} from '@/features/notifications/api';
import {
  cellKey,
  changedCells,
  draftOf,
  type Cell,
  type Draft,
  type EventKind,
  type Severity,
} from '@/features/notifications/rulesDraft';
import { keptRead } from '@/shared/ui/keptRead';
import { statusKey } from '@/shared/ui/StatusBadge';
import { showApiError, showDone } from '@/shared/ui/notify';
import { registerUnsavedSource } from '@/shared/ui/unsavedSources';
import { t } from '@/shared/i18n';

/**
 * Severity threshold options.
 *
 * ⛔ The list is written out here rather than collected from existing rules: a cell
 * that has no rule yet must also offer all three. `satisfies` checks it against the
 * server type — if a value disappears or is added, the file will not compile.
 */
const Severities = ['Info', 'Warning', 'Error'] as const satisfies readonly Severity[];

/**
 * The threshold for a freshly enabled cell is `Info`, i.e. "let everything through".
 *
 * ⛔ The decision is named because a silent default is costly here. The checkbox means
 * "notify me about this event"; any higher threshold would mean the person has
 * just asked for a notification — and will not get it until the event reaches
 * the chosen level. Silence nobody asked for is worse than an extra email:
 * a narrowed threshold is visible on screen, while an unsent message is visible nowhere.
 */
const DefaultSeverity: Severity = 'Info';

/** Rules cache key — shared with the templates panel (`NotificationRulesKey`, `api.ts`). */
const RulesKey = NotificationRulesKey;

/*
 * ⚠ The channels key is `NotificationChannelsKey` from `api.ts`, not a local
 * constant: this block and `ChannelsPanel` read the same
 * `listNotificationChannels()`, and a channel mutation in `ChannelsPanel` must
 * invalidate exactly the cache entry that is re-read here. Before the fix this block
 * had its own local constant `['notifications', 'channels']`, while
 * `ChannelsPanel` invalidated `['notification-channels']` — a different key
 * content, i.e. a different React Query cache entry: a channel mutation (create,
 * edit, delete) invalidated only the `ChannelsPanel` cache, and this panel
 * stayed with stale data until something else forced a remount (`F5`) —
 * see the comment at the constant definition.
 */

/**
 * Notification rules matrix "event × channel" (`BE-33b`, screen
 * `/admin/notifications`).
 *
 * ⚠ The block is self-contained: it makes both requests itself. There are deliberately no props —
 * otherwise the page would have to know about two server addresses and about the order in which
 * they may be shown, i.e. rule `L10` would have to be observed there as well.
 *
 * ⛔ **The order of states is refusal → pending → data, and it is not a formality here**
 * (directive No. 15 §0, rule `L10`: "no permissions" ≠ "empty" ≠ "nothing
 * configured"). `replaceNotificationRules` replaces the matrix ENTIRELY: a cell that
 * is absent from the body disappears. So a matrix drawn from an unknown state is not
 * "showing less than there is" but a button that would save an EMPTY matrix over the
 * existing rules, i.e. silently disable all system notifications. Therefore when
 * either of the two requests is refused there is no table at all, and with it
 * there is no save button.
 *
 * ⛔ `AsyncBoundary` is deliberately not used here: it draws its own `<Title
 * order={4}>` and breaks `heading-order` (gates `a11y (dark)`/`a11y (light)`). This is the
 * same reason `DocumentPage` did not use it for `ValidationPanel`.
 *
 * ⚠ "Zero channels" is the THIRD state, not the same as a refusal: the matrix axis
 * is empty, there is nothing to draw, and this must be said in words, not with a table of
 * a single header column.
 */
export function RulesMatrixPanel(): JSX.Element {
  const queryClient = useQueryClient();

  const rules = useQuery<NotificationRuleMatrix>({ queryKey: RulesKey, queryFn: getNotificationRules });
  const channels = useQuery<NotificationChannel[]>({
    queryKey: NotificationChannelsKey,
    queryFn: listNotificationChannels,
  });

  const [draft, setDraft] = useState<Draft>(new Map());
  /**
   * Reference point — the server response on which editing started.
   *
   * ⛔ Audit U14a: before the fix the draft was overwritten by EVERY new `rules.data`
   * (window focus — `refetchOnWindowFocus` is enabled by default), there was no
   * "changed" indicator, and leaving the page silently lost the edits.
   */
  const [seed, setSeed] = useState<Draft | null>(null);

  const changed = seed === null ? 0 : changedCells(seed, draft);
  const dirty = changed > 0;

  // ⚠ A snapshot for the fill effect: it reads the state at the moment of the response, not at
  // the moment of declaration, and must not depend on `draft` (otherwise every edit
  // would restart it).
  const latest = useRef({ draft, dirty });
  useEffect(() => {
    latest.current = { draft, dirty };
  });

  /*
   * ⛔ A server response fills the draft only when it has nothing to
   * lose: unchanged — or already equal to the response. An unchanged draft follows
   * the server (a new response is a new reference point); a changed one is NOT touched by
   * a background refetch.
   */
  useEffect(() => {
    if (rules.data === undefined) return;

    const incoming = draftOf(rules.data.rules);
    const current = latest.current;
    if (current.dirty && changedCells(incoming, current.draft) > 0) return;

    setDraft(incoming);
    setSeed(incoming);
  }, [rules.data]);

  /*
   * ⚠ The source for `UnsavedGuard` exists only WHILE the draft is changed. There is deliberately
   * no `flush`: a silent `PUT` of the whole matrix on navigation (without a version —
   * U14b) could unnoticeably overwrite someone else's edit and disable alerts; so the
   * guard shows a dialog, as it does for `grants`.
   */
  useEffect(() => {
    if (!dirty) return undefined;

    return registerUnsavedSource('notification-rules', {
      hasUnsaved: () => true,
      unsavedCount: () => changed,
    });
  }, [dirty, changed]);

  // ⚠ The router does not block closing or reloading the tab — the standard
  // browser prompt applies here, and only while there is something to lose.
  useEffect(() => {
    if (!dirty) return undefined;

    const warn = (event: BeforeUnloadEvent): void => {
      event.preventDefault();
      // Old browsers show the prompt only for a non-empty `returnValue`.
      event.returnValue = '';
    };

    window.addEventListener('beforeunload', warn);

    return () => window.removeEventListener('beforeunload', warn);
  }, [dirty]);

  const save = useMutation({
    mutationFn: (next: NotificationRule[]) => replaceNotificationRules(next),
    onSuccess: (saved: NotificationRuleMatrix) => {
      // ⚠ The saved state becomes the new reference point BEFORE the cache is updated: otherwise
      // a response that differs from the draft in any way would leave it
      // "changed" and the fill effect would not pick it up.
      const savedDraft = draftOf(saved.rules);
      setDraft(savedDraft);
      setSeed(savedDraft);

      // ⚠ The PUT response is ALREADY the whole matrix (`NotificationRuleMatrix`), so
      // invalidation with a repeated GET would be an extra request for the same
      // data — and an extra moment when the screen shows stale content.
      queryClient.setQueryData(RulesKey, saved);
      showDone(t('notifications.rulesSaved'));
    },
    onError: (error: unknown) => {
      showApiError(error);
    },
  });

  // ⛔ Step 1 — REFUSAL. It does not matter which of the two requests failed: without channels there is no
  // axis, without rules there are no values, and in both cases an assembled table would be
  // a fabrication that the save button would turn into truth.
  // ✎ F322: with both read before, a passing failure takes neither the table nor the changed cells away.
  const { lost, notice } = keptRead(rules, channels);
  if (lost !== null) return lost;

  /*
   * ⛔ Step 2 — PENDING. An empty matrix here would read as "there are no rules",
   * while in fact nothing is known about them yet.
   *
   * ⚠ `data === undefined` is checked next to `isPending`, although after
   * step 1 this should already follow. The TanStack types do not prove it (refusal
   * and success are different branches of the union, and narrowing over TWO different queries together
   * does not reach `data`), and a `!` at this spot would crash the whole
   * render in exactly the case we did not foresee.
   */
  if (
    rules.data === undefined ||
    channels.data === undefined
  ) {
    return (
      <Stack gap="xs" aria-busy="true">
        <Skeleton height={28} />
        <Skeleton height={28} />
        <Skeleton height={28} />
      </Stack>
    );
  }

  const channelList = channels.data;
  const matrix = rules.data;

  // ⛔ Step 3 — EMPTY, and this is a successful response, not a failure: there are really
  // no channels. The matrix axis is empty, so there is no table — but the reason is named
  // in words, not by the absence of columns.
  //
  // ⚠ Its own key (`notifications.rulesNoChannels`/`…Hint`), NOT
  // `notifications.noChannels`/`notifications.noChannelsHint` from `ChannelsPanel`
  // above this block: that one says "there are no channels", this one — "there are no rules because there are
  // no channels". The same text under different headings would read as a broken
  // render that printed one block twice (checked by live review of
  // `/admin/notifications` on an empty stand).
  if (channelList.length === 0) {
    return (
      <Stack gap="xs">
        <Text>{t('notifications.rulesNoChannels')}</Text>
        <Text size="sm" c="dimmed">
          {t('notifications.rulesNoChannelsHint')}
        </Text>
      </Stack>
    );
  }

  /**
   * Request body: ALL enabled cells, in screen order.
   *
   * ⛔ A disabled cell is REMOVED from the body rather than sent with `isEnabled: false`.
   * The server replaces the matrix entirely, so "no cell" already means "the rule
   * is not in effect" — and a row with `isEnabled: false` would say the same thing a second time in other
   * words. Two ways of recording the same truth diverge: after
   * saving the server would return what we sent, and the next reader would have to
   * know that empty and disabled are the same thing. The price of the decision is named: the severity
   * threshold of a disabled cell is not stored, and re-enabling
   * starts from {@link DefaultSeverity}.
   *
   * ⚠ A channel that is no longer in the `/channels` response does not make it into the body: the matrix
   * axis is the current list of channels, not what rules once referred to.
   */
  function enabledRules(): NotificationRule[] {
    const next: NotificationRule[] = [];

    for (const eventKind of matrix.eventKinds) {
      for (const channel of channelList) {
        const cell = draft.get(cellKey(eventKind, channel.id));

        if (cell === undefined || !cell.isEnabled) continue;

        next.push({
          channelId: channel.id,
          eventKind,
          isEnabled: true,
          minSeverity: cell.minSeverity,
        });
      }
    }

    return next;
  }

  /*
   * ⛔ L9-28: the matrix is locked for the duration of the `PUT`. `onSuccess` sets the draft to the
   * server RESPONSE (`setDraft(savedDraft)`), so a cell changed between
   * the click on "Save" and the response would silently vanish: it was not in the request body,
   * and the draft is overwritten with the saved state.
   */
  const locked = save.isPending;

  function setCell(eventKind: EventKind, channelId: number, cell: Cell): void {
    setDraft((previous) => new Map(previous).set(cellKey(eventKind, channelId), cell));
  }

  /*
   * ✎ fx-workflow-mail-silent (16.12): the mail rule is enabled, but some people have no address — addressed emails
   * (submission/return/approval) and role-based channels will not reach them. On the live copy NOBODY had an address,
   * and the email was silently never queued. The number comes from the server (mailAudience), shown only when a rule for the mail channel is in effect.
   */
  const audience = matrix.mailAudience;
  const mailRuleOn = matrix.rules.some(
    (rule) => rule.isEnabled && channelList.some((channel) => channel.id === rule.channelId && channel.kind === 'Smtp'),
  );

  return (
    <Stack gap="sm">
      {notice}
      {audience != null && audience.withoutEmail > 0 && mailRuleOn && (
        <Alert
          color="yellow"
          variant="light"
          title={t('notifications.usersWithoutEmailTitle')}
          data-testid="notification-rules-no-email"
        >
          {t('notifications.usersWithoutEmail', { count: audience.withoutEmail, total: audience.activeUsers })}
        </Alert>
      )}
      {/*
       * ⚠ The table name is an `aria-label`, not its own heading: a separate
       * `<Title>` inside the block breaks `heading-order` exactly the same way as
       * `AsyncBoundary` does, and that is why it is not used here. The screen heading
       * is set by the page.
       */}
      {/* ⛔ `X-19`: a column for EACH channel (checkbox + `Select` 120 px) —
          the matrix is wider than the page already at three channels at 1280 px, and
          the page scrolled HORIZONTALLY AS A WHOLE together with the block headings
          above it. `KIT.md` §6.5: the page does not scroll horizontally, wide content
          goes in its own `overflow:auto` (the same technique as `ChannelsPanel`/
          `DeliveriesPanel` nearby and `SecurityPage`/`PeriodsPage`). */}
      <ScrollArea type="auto" offsetScrollbars>
        <Table striped withTableBorder aria-label={t('notifications.rules')} className="ecr-sticky-head">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('notifications.event')}</Table.Th>
              {channelList.map((channel) => (
                <Table.Th key={channel.id}>{channel.name}</Table.Th>
              ))}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {/*
             * ⛔ Rows are the SERVER's `eventKinds`, not the events for which a rule already exists.
             * A matrix of only populated rows would not let you create the first
             * rule for an event: "no rule" would look like "the event does not exist"
             * (this is exactly what the `NotificationRuleMatrix` contract says).
             */}
            {matrix.eventKinds.map((eventKind) => {
              const eventLabel = t(`notifications.event.${eventKind}`);

              return (
                <Table.Tr key={eventKind}>
                  <Table.Th scope="row">{eventLabel}</Table.Th>

                  {channelList.map((channel) => {
                    const cell = draft.get(cellKey(eventKind, channel.id)) ?? {
                      isEnabled: false,
                      minSeverity: DefaultSeverity,
                    };

                    return (
                      <Table.Td key={channel.id}>
                        <Group gap="xs" wrap="nowrap">
                          {/*
                           * ⚠ The label is an `aria-label`, and it names BOTH
                           * coordinates of the cell. A screen reader does not associate the row's and column's `<th>`
                           * with the field inside `<td>`: without a name the
                           * user hears "checkbox" as many times as there are cells in the
                           * matrix, and never learns which
                           * one is which.
                           */}
                          <Checkbox
                            size="xs"
                            aria-label={`${eventLabel} · ${channel.name}`}
                            checked={cell.isEnabled}
                            disabled={locked}
                            onChange={(event) =>
                              setCell(eventKind, channel.id, {
                                ...cell,
                                isEnabled: event.currentTarget.checked,
                              })
                            }
                          />

                          {/*
                           * ⛔ Option labels are `t(statusKey('severity', …))`,
                           * not the codes themselves: `Info`/`Warning`/`Error` are members of the
                           * server enum, they are not translated and carry no
                           * tone (directive No. 15 §2, the same key that draws
                           * `StatusBadge`).
                           *
                           * ⚠ The threshold is unavailable while the cell is disabled: a rule
                           * that will not be in the matrix has no threshold — and a field that
                           * accepts a value and silently discards it promises
                           * more than it does.
                           */}
                          <Select
                            size="xs"
                            miw={120}
                            aria-label={`${t('notifications.minSeverity')} · ${eventLabel} · ${channel.name}`}
                            data={Severities.map((value) => ({
                              value,
                              label: t(statusKey('severity', value)),
                            }))}
                            value={cell.minSeverity}
                            disabled={!cell.isEnabled || locked}
                            allowDeselect={false}
                            onChange={(value) => {
                              if (value === null) return;

                              setCell(eventKind, channel.id, {
                                ...cell,
                                minSeverity: value as Severity,
                              });
                            }}
                          />
                        </Group>
                      </Table.Td>
                    );
                  })}
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      </ScrollArea>

      <Group gap="xs">
        {/* ⚠ With no changes there is nothing to save: an active button here would only overwrite
            the matrix with what already exists — or with someone else's edit that the screen has not seen yet. */}
        <Button
          loading={save.isPending}
          // F322: the server keeps no version of it, so what is shown could be written over a newer edit unseen.
          disabled={!dirty || notice !== null}
          onClick={() => save.mutate(enabledRules())}
        >
          {t('notifications.saveRules')}
        </Button>

        {/* Cancel returns the draft to the LAST server response, not to
            the old reference point: discarding their edits, the person wants to see
            the current state. */}
        <Button
          variant="default"
          disabled={!dirty || save.isPending}
          onClick={() => {
            const current = draftOf(matrix.rules);
            setDraft(current);
            setSeed(current);
          }}
        >
          {t('common.cancel')}
        </Button>

        {dirty && (
          <Text size="xs" c="dimmed" fs="italic" data-testid="notification-rules-unsaved">
            {t('notifications.rulesUnsaved')}
          </Text>
        )}
      </Group>
    </Stack>
  );
}
