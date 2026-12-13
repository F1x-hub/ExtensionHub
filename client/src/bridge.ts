// One request to the hub over native messaging, protocol v2. Chrome starts a
// hub process per message, so every call stands alone.

import type { HubPlatform, HubStatus } from './types';

export const PROTOCOL_VERSION = 2;
export const CALL_TIMEOUT_MS = 20_000;

/** Why the hub could not be asked at all. */
export type Unreachable = Exclude<HubStatus, 'unknown' | 'ok'>;

export class HubError extends Error {
  /** A hub error code, or HUB_MISSING, HUB_FORBIDDEN, HUB_FAILING, HUB_OUTDATED. */
  readonly code: string;
  /** Set when there was no answer of protocol v2 at all. */
  readonly unreachable: Unreachable | null;

  constructor(code: string, message: string, unreachable: Unreachable | null = null) {
    super(message);
    this.name = 'HubError';
    this.code = code;
    this.unreachable = unreachable;
  }
}

export type HubAnswer = Record<string, unknown>;

export interface Bridge {
  /** The hub's answer with ok: true. Anything else is thrown as HubError. */
  call(action: string, fields?: Record<string, unknown>): Promise<HubAnswer>;
}

const UNREACHABLE_CODES: Record<Unreachable, string> = {
  missing: 'HUB_MISSING',
  forbidden: 'HUB_FORBIDDEN',
  failing: 'HUB_FAILING',
  outdated: 'HUB_OUTDATED',
};

function unreachable(kind: Unreachable, message: string): HubError {
  return new HubError(UNREACHABLE_CODES[kind], message, kind);
}

/** Chrome's own error texts for sendNativeMessage. */
export function classifyTransportError(message: string): Unreachable {
  if (/host not found/i.test(message)) return 'missing';
  if (/forbidden/i.test(message)) return 'forbidden';
  return 'failing';
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

export function createBridge(platform: HubPlatform, hostName: string, productId: string): Bridge {
  return {
    async call(action, fields = {}) {
      const requestId = platform.uuid();
      const request = { ...fields, protocolVersion: PROTOCOL_VERSION, productId, requestId, action };

      let answer: unknown;
      const answered = new AbortController();
      try {
        const timeout = platform.sleep(CALL_TIMEOUT_MS, answered.signal).then(() => {
          throw new HubError('HUB_FAILING', 'Extension Hub did not answer in 20 seconds.', 'failing');
        });
        // A build without the nativeMessaging permission has no such function.
        const sent = Promise.resolve().then(() => platform.sendNativeMessage(hostName, request));
        sent.catch(() => undefined); // the loser of the race must not go unhandled
        timeout.catch(() => undefined);
        answer = await Promise.race([sent, timeout]);
      } catch (error) {
        if (error instanceof HubError) throw error;
        const message = error instanceof Error ? error.message : String(error);
        throw unreachable(classifyTransportError(message), message);
      } finally {
        answered.abort(); // no timer is left behind
      }

      if (!isObject(answer)) throw unreachable('failing', 'Extension Hub answered something that is not an object.');
      // A hub 1.x answers in its own shape: it has to be updated first.
      if (answer.protocolVersion !== PROTOCOL_VERSION || typeof answer.ok !== 'boolean')
        throw unreachable('outdated', 'Extension Hub is older than this extension needs.');
      if (answer.productId !== productId || (answer.requestId !== undefined && answer.requestId !== requestId))
        throw unreachable('failing', 'Extension Hub answered another request.');

      if (answer.ok) return answer;
      const code = typeof answer.errorCode === 'string' && answer.errorCode ? answer.errorCode : 'HOST_REQUEST_FAILED';
      throw new HubError(code, typeof answer.error === 'string' ? answer.error : code);
    },
  };
}

/** The nonce of a proof file the hub placed in the extension folder. */
export async function readProof(platform: HubPlatform, fileName: unknown): Promise<string | null> {
  if (typeof fileName !== 'string' || !/^hub-proof-[0-9a-f]{16}\.json$/.test(fileName)) return null;
  const text = await platform.readExtensionFile(fileName);
  if (text === null) return null;
  try {
    const parsed: unknown = JSON.parse(text);
    return isObject(parsed) && typeof parsed.nonce === 'string' && parsed.nonce ? parsed.nonce : null;
  } catch {
    return null;
  }
}
