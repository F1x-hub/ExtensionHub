// What the pages of an extension use: commands to the client in the service
// worker, the state it keeps, and the question "are you busy?".

import { MESSAGE_TYPE } from './client';
import { chromeApi, isOwnPage } from './platform';
import { STATE_KEY } from './store';
import type { BusyReason, HubCommand, HubCommandResult, HubReport, HubState, PageBusyOptions } from './types';

const BUSY_QUESTION = 'extension-hub:busy?';
const BUSY_ANSWER = 'extension-hub:busy';
/** Contexts a person can be working in. */
const PAGE_CONTEXTS = ['TAB', 'POPUP', 'SIDE_PANEL'];

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function stateOf(value: unknown): HubState | null {
  return isObject(value) && value.schema === 1 ? (value as unknown as HubState) : null;
}

/**
 * The state as a page may show it. Right after an update the storage still
 * holds what the previous version's worker wrote ("updating", its notice about
 * the update before this one) until the new worker saves its own: a page of
 * the new version must not show that, nor dismiss a notice it never showed.
 */
function ownStateOf(value: unknown, runningVersion: string): HubState | null {
  const state = stateOf(value);
  return state && state.runningVersion === runningVersion ? state : null;
}

function reasonsOf(value: unknown): BusyReason[] {
  if (!Array.isArray(value)) return [];
  const reasons: BusyReason[] = [];
  for (const item of value) {
    if (!isObject(item) || typeof item.id !== 'string' || item.id === '') continue;
    reasons.push(typeof item.label === 'string' && item.label ? { id: item.id, label: item.label } : { id: item.id });
  }
  return reasons;
}

export async function sendCommand(command: HubCommand): Promise<HubCommandResult | HubReport> {
  const answer = await chromeApi().runtime.sendMessage({ ...command, type: MESSAGE_TYPE });
  if (!isObject(answer) || typeof answer.ok !== 'boolean') throw new Error('The extension worker did not answer.');
  return answer as unknown as HubCommandResult | HubReport;
}

export async function readState(): Promise<HubState | null> {
  const api = chromeApi();
  const stored = await api.storage.local.get([STATE_KEY]);
  return ownStateOf(stored[STATE_KEY], api.runtime.getManifest().version);
}

export function watchState(listener: (state: HubState) => void): () => void {
  const api = chromeApi();
  const onChanged = (changes: Record<string, { newValue?: unknown }>, area: string) => {
    if (area !== 'local') return;
    const state = ownStateOf(changes[STATE_KEY]?.newValue, api.runtime.getManifest().version);
    if (state) listener(state);
  };
  api.storage.onChanged.addListener(onChanged);
  return () => api.storage.onChanged.removeListener(onChanged);
}

/** In a page: answers the worker's question with what the page is doing now. */
export function answerBusyQuestions(getReasons: () => BusyReason[] | Promise<BusyReason[]>): () => void {
  const api = chromeApi();
  const onMessage = (message: unknown, sender: { id?: string; url?: string; origin?: string }) => {
    if (!isObject(message) || message.type !== BUSY_QUESTION || typeof message.id !== 'string' || !isOwnPage(api, sender))
      return undefined;
    const id = message.id;
    Promise.resolve()
      .then(getReasons)
      // A page that cannot tell is busy.
      .then(reasonsOf, (): BusyReason[] => [{ id: 'busy-check-failed' }])
      .then((reasons) => api.runtime.sendMessage({ type: BUSY_ANSWER, id, reasons }))
      .catch(() => undefined);
    return undefined;
  };
  api.runtime.onMessage.addListener(onMessage);
  return () => api.runtime.onMessage.removeListener(onMessage);
}

interface Question {
  reasons: BusyReason[];
  answers: number;
  expected: number | null;
  finish: () => void;
}

/** In the worker: asks every open page. The result goes to `busyReasons` of the client. */
export function askPages(options: PageBusyOptions = {}): () => Promise<BusyReason[]> {
  const api = chromeApi();
  const timeoutMs = typeof options.timeoutMs === 'number' && options.timeoutMs > 0 ? options.timeoutMs : 1500;
  const silentIsBusy = options.silentPagesAreBusy !== false;
  const open = new Map<string, Question>();
  let asked = 0;

  api.runtime.onMessage.addListener((message, sender) => {
    if (!isObject(message) || message.type !== BUSY_ANSWER || typeof message.id !== 'string' || !isOwnPage(api, sender))
      return undefined;
    const question = open.get(message.id);
    if (!question) return undefined;
    question.answers += 1;
    question.reasons.push(...reasonsOf(message.reasons));
    if (question.expected !== null && question.answers >= question.expected) question.finish();
    return undefined;
  });

  return async () => {
    let pages: number | null = null;
    try {
      if (api.runtime.getContexts) pages = (await api.runtime.getContexts({ contextTypes: PAGE_CONTEXTS })).length;
    } catch {
      pages = null;
    }
    if (pages === 0) return [];

    asked += 1;
    const id = `${Date.now().toString(36)}-${asked}`;
    const question: Question = { reasons: [], answers: 0, expected: pages, finish: () => undefined };
    const answered = new Promise<void>((resolve) => {
      question.finish = resolve;
      setTimeout(resolve, timeoutMs);
    });
    open.set(id, question);
    // Rejects when no page listens; the count above decides what that means.
    api.runtime.sendMessage({ type: BUSY_QUESTION, id }).catch(() => undefined);
    await answered;
    open.delete(id);

    const seen = new Set<string>();
    const reasons = question.reasons.filter((reason) => !seen.has(reason.id) && Boolean(seen.add(reason.id)));
    if (silentIsBusy && pages !== null && question.answers < pages) reasons.push({ id: 'page-silent' });
    return reasons;
  };
}
