import { BroadcastChannel as ChannelOfThreads } from 'node:worker_threads';
import { afterEach, describe, expect, it } from 'vitest';
import { listenIdleMessages, resetIdleChannelForTests, type IdleMessage } from '@/shared/session/idleChannel';

/** Test files run in threads at the same time, and in Node a channel reaches all of them: a sign-out in one file ended the page of another. */
describe('a channel between the tabs stays inside its test file', () => {
  const opened: { close: () => void }[] = [];

  afterEach(() => {
    for (const channel of opened.splice(0)) channel.close();
    resetIdleChannelForTests();
  });

  it('a sign-out for idleness of another thread does not come here, one of a tab of this file does', async () => {
    const heard: IdleMessage[] = [];
    const stop = listenIdleMessages((message) => heard.push(message));
    const otherThread = new ChannelOfThreads('ecr.idle');
    const otherTab = new BroadcastChannel('ecr.idle');
    opened.push(otherThread, otherTab);

    otherThread.postMessage({ type: 'expired', minutes: 7 });
    otherTab.postMessage({ type: 'expired', minutes: 3 });

    await expect.poll(() => heard).toContainEqual({ type: 'expired', minutes: 3 });
    expect(heard).toEqual([{ type: 'expired', minutes: 3 }]);
    stop();
  });
});
