// Strict typed selection channel bus for composed multi-pane docks and cross-window links (D579).
// Selection channels carry opaque identifiers ONLY — never prices, marks, PV, P&L, quantities,
// contexts, or authority. Every subscribing panel performs its own authorized backend read under
// the active header close and knowledge cutoff.

export const channelIds = ['a', 'b', 'c', 'd'] as const;
export type ChannelId = (typeof channelIds)[number];

export const channelLabels: Record<ChannelId, string> = {
  a: 'Channel A',
  b: 'Channel B',
  c: 'Channel C',
  d: 'Channel D',
};

export type SelectionSignal =
  | {
      kind: 'trade';
      tradeId: string;
      bindingId: string | null;
      reference: string;
      bookId: string;
      curveCode: string | null;
    }
  | {kind: 'book'; bookId: string; portfolioId: string | null}
  | {kind: 'curve'; curveCode: string}
  | {kind: 'iso_node'; isoMarketCode: string; nodeId: string}
  | {kind: 'iso_auction'; isoMarketCode: string; auctionId: string}
  | {kind: 'party'; partyId: string; partyKind: 'counterparty' | 'legal_entity'}
  | {kind: 'clear'};

export type SelectionWireMessage = {
  v: 1;
  session: string;
  windowId: string;
  channel: ChannelId;
  sourcePanelId: string;
  signal: SelectionSignal;
};

function refuse(why: string): never {
  throw Error(`Selection channel message refused: ${why}.`);
}

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const zeroUuid = '00000000-0000-0000-0000-000000000000';
const panelIdPattern = /^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/;
const controlPattern = /[\u0000-\u001f\u007f-\u009f]/;

const isPlainObject = (x: unknown): x is Record<string, unknown> =>
  typeof x === 'object' && x !== null && !Array.isArray(x) && Object.getPrototypeOf(x) === Object.prototype;

const text = (x: unknown, maxLength = 200): string => {
  if (typeof x !== 'string' || x.length === 0 || x.length > maxLength || x !== x.trim() || controlPattern.test(x)) {
    refuse('identifier text is missing or invalid');
  }
  return x;
};

const optionalText = (x: unknown, maxLength = 200): string | null => (x === null ? null : text(x, maxLength));

const uuid = (x: unknown): string => {
  const value = text(x, 36);
  const lower = value.toLowerCase();
  if (!uuidPattern.test(value) || lower === zeroUuid) refuse('UUID identifier is invalid');
  return lower;
};

const optionalUuid = (x: unknown): string | null => (x === null ? null : uuid(x));

const exactKeys = (obj: Record<string, unknown>, keys: readonly string[]): void => {
  const actual = Object.keys(obj);
  if (actual.length !== keys.length || !keys.every(k => Object.hasOwn(obj, k))) {
    refuse('selection payload has missing or extra fields');
  }
};

/** Strictly validates a selection signal and returns a fresh plain object with no unchecked fields. */
export function parseSelectionSignal(value: unknown): SelectionSignal {
  if (!isPlainObject(value) || typeof value.kind !== 'string') refuse('selection signal is malformed');
  switch (value.kind) {
    case 'trade':
      exactKeys(value, ['kind', 'tradeId', 'bindingId', 'reference', 'bookId', 'curveCode']);
      return {
        kind: 'trade',
        tradeId: uuid(value.tradeId),
        bindingId: optionalUuid(value.bindingId),
        reference: text(value.reference, 80),
        bookId: uuid(value.bookId),
        curveCode: optionalText(value.curveCode, 80),
      };
    case 'book':
      exactKeys(value, ['kind', 'bookId', 'portfolioId']);
      return {
        kind: 'book',
        bookId: uuid(value.bookId),
        portfolioId: optionalUuid(value.portfolioId),
      };
    case 'curve':
      exactKeys(value, ['kind', 'curveCode']);
      return {kind: 'curve', curveCode: text(value.curveCode, 80)};
    case 'iso_node':
      exactKeys(value, ['kind', 'isoMarketCode', 'nodeId']);
      return {
        kind: 'iso_node',
        isoMarketCode: text(value.isoMarketCode, 32),
        nodeId: uuid(value.nodeId),
      };
    case 'iso_auction':
      exactKeys(value, ['kind', 'isoMarketCode', 'auctionId']);
      return {
        kind: 'iso_auction',
        isoMarketCode: text(value.isoMarketCode, 32),
        auctionId: uuid(value.auctionId),
      };
    case 'party':
      exactKeys(value, ['kind', 'partyId', 'partyKind']);
      if (value.partyKind !== 'counterparty' && value.partyKind !== 'legal_entity') {
        refuse('party kind is invalid');
      }
      return {
        kind: 'party',
        partyId: uuid(value.partyId),
        partyKind: value.partyKind,
      };
    case 'clear':
      exactKeys(value, ['kind']);
      return {kind: 'clear'};
    default:
      refuse('selection signal kind is unknown');
  }
}

export function isChannelId(value: unknown): value is ChannelId {
  return typeof value === 'string' && (channelIds as readonly string[]).includes(value);
}

/** Validates a cross-window selection message against version 1 and the active session identifier. */
export function readSelectionMessage(value: unknown, session: string): SelectionWireMessage {
  if (!isPlainObject(value)) refuse('message is not a plain object');
  exactKeys(value, ['v', 'session', 'windowId', 'channel', 'sourcePanelId', 'signal']);
  if (value.v !== 1) refuse('message version is not 1');
  if (typeof value.session !== 'string' || !session || value.session !== session) {
    refuse('message belongs to another session');
  }
  const windowId = text(value.windowId, 80);
  if (!isChannelId(value.channel)) refuse('channel id is unknown');
  if (typeof value.sourcePanelId !== 'string' || !panelIdPattern.test(value.sourcePanelId)) {
    refuse('source panel id is invalid');
  }
  return {
    v: 1,
    session,
    windowId,
    channel: value.channel,
    sourcePanelId: value.sourcePanelId,
    signal: parseSelectionSignal(value.signal),
  };
}

export function describeSelectionSignal(signal: SelectionSignal): string {
  switch (signal.kind) {
    case 'trade':
      return `Trade ${signal.reference}`;
    case 'book':
      return 'Selected book';
    case 'curve':
      return `Curve ${signal.curveCode}`;
    case 'iso_node':
      return `${signal.isoMarketCode} node`;
    case 'iso_auction':
      return `${signal.isoMarketCode} auction`;
    case 'party':
      return signal.partyKind === 'legal_entity' ? 'Selected legal entity' : 'Selected counterparty';
    case 'clear':
      return 'Cleared';
  }
}

export type SelectionListener = (signal: SelectionSignal, sourcePanelId: string) => void;

export type SelectionBus = {
  publish(channel: ChannelId, sourcePanelId: string, signal: SelectionSignal): void;
  subscribe(channel: ChannelId, panelId: string, listener: SelectionListener): () => void;
  onAny(listener: (channel: ChannelId, signal: SelectionSignal | null) => void): () => void;
  latest(channel: ChannelId): SelectionSignal | null;
  clearAll(sourcePanelId?: string): void;
  destroy(): void;
};

/**
 * In-window + same-session cross-window typed selection bus.
 * Dropping malformed or foreign-session BroadcastChannel frames keeps the event loop isolated.
 */
export function createSelectionBus(session: string | null, windowId = crypto.randomUUID()): SelectionBus {
  const listeners = new Map<ChannelId, Set<{panelId: string; listener: SelectionListener}>>();
  const anyListeners = new Set<(channel: ChannelId, signal: SelectionSignal | null) => void>();
  const current = new Map<ChannelId, SelectionSignal | null>();
  for (const ch of channelIds) {
    listeners.set(ch, new Set());
    current.set(ch, null);
  }

  let closed = false;
  let broadcast: BroadcastChannel | null = null;
  if (session && typeof BroadcastChannel === 'function') {
    try {
      broadcast = new BroadcastChannel('openetrm-selection');
      broadcast.onmessage = event => {
        if (closed || !session) return;
        let msg: SelectionWireMessage;
        try {
          msg = readSelectionMessage(event.data, session);
        } catch {
          return;
        }
        if (msg.windowId === windowId) return;
        deliver(msg.channel, msg.sourcePanelId, msg.signal, false);
      };
    } catch {
      broadcast = null;
    }
  }

  const queue: {channel: ChannelId; sourcePanelId: string; signal: SelectionSignal; sendRemote: boolean}[] = [];
  let delivering = false;
  const maxQueueLength = 16;

  function deliver(channel: ChannelId, sourcePanelId: string, rawSignal: SelectionSignal, sendRemote: boolean) {
    if (closed) return;
    const signal = parseSelectionSignal(rawSignal);
    if (delivering) {
      if (queue.length >= maxQueueLength) {
        console.error('Selection channel re-entrant queue limit reached; dropping cyclic signal.');
        return;
      }
      queue.push({channel, sourcePanelId, signal, sendRemote});
      return;
    }
    delivering = true;
    try {
      let item: {channel: ChannelId; sourcePanelId: string; signal: SelectionSignal; sendRemote: boolean} | undefined = {
        channel,
        sourcePanelId,
        signal,
        sendRemote,
      };
      let processed = 0;
      while (item && !closed) {
        if (++processed > maxQueueLength) {
          console.error('Selection channel re-entrant delivery limit reached.');
          queue.length = 0;
          break;
        }
        const nextState = item.signal.kind === 'clear' ? null : item.signal;
        current.set(item.channel, nextState);

        for (const cb of anyListeners) {
          try {
            cb(item.channel, nextState ? parseSelectionSignal(nextState) : null);
          } catch (error) {
            console.error('Selection channel observer failed.', error);
          }
        }
        if (item.sendRemote && broadcast && session) {
          try {
            const wire = readSelectionMessage(
              {v: 1, session, windowId, channel: item.channel, sourcePanelId: item.sourcePanelId, signal: item.signal},
              session,
            );
            broadcast.postMessage(wire);
          } catch {
            // Never break in-window dispatch if a closed BroadcastChannel throws.
          }
        }
        for (const sub of listeners.get(item.channel) ?? []) {
          // Only suppress self-echo on local sends; remote windows may reuse the same panelId.
          if (item.sendRemote && sub.panelId === item.sourcePanelId) continue;
          try {
            sub.listener(parseSelectionSignal(item.signal), item.sourcePanelId);
          } catch (error) {
            console.error('Selection channel listener failed.', error);
          }
        }
        item = queue.shift();
      }
    } finally {
      queue.length = 0;
      delivering = false;
    }
  }

  return {
    publish(channel, sourcePanelId, signal) {
      if (!isChannelId(channel)) refuse('channel id is unknown');
      if (!panelIdPattern.test(sourcePanelId)) refuse('source panel id is invalid');
      deliver(channel, sourcePanelId, signal, true);
    },
    subscribe(channel, panelId, listener) {
      const entry = {panelId, listener};
      listeners.get(channel)?.add(entry);
      return () => {
        listeners.get(channel)?.delete(entry);
      };
    },
    onAny(listener) {
      anyListeners.add(listener);
      return () => {
        anyListeners.delete(listener);
      };
    },
    latest(channel) {
      const sig = current.get(channel);
      return sig ? parseSelectionSignal(sig) : null;
    },
    clearAll(sourcePanelId = 'dock-toolbar') {
      for (const ch of channelIds) {
        if (current.get(ch) !== null) deliver(ch, sourcePanelId, {kind: 'clear'}, true);
      }
    },
    destroy() {
      closed = true;
      for (const set of listeners.values()) set.clear();
      anyListeners.clear();
      for (const ch of channelIds) current.set(ch, null);
      if (broadcast) {
        broadcast.onmessage = null;
        broadcast.close();
        broadcast = null;
      }
    },
  };
}
