import test from 'node:test';
import assert from 'node:assert/strict';
import {
  channelIds,
  createSelectionBus,
  parseSelectionSignal,
  readSelectionMessage,
} from '../dist/selection-channel.js';

const SESSION = 'session-2b';
const TRADE_ID = '11111111-1111-4111-8111-111111111111';
const BINDING_ID = '22222222-2222-4222-8222-222222222222';
const BOOK_ID = '33333333-3333-4333-8333-333333333333';
const PORTFOLIO_ID = '44444444-4444-4444-8444-444444444444';
const NODE_ID = '55555555-5555-4555-8555-555555555555';
const AUCTION_ID = '66666666-6666-4666-8666-666666666666';
const PARTY_ID = '77777777-7777-4777-8777-777777777777';

const validSignals = [
  {kind: 'trade', tradeId: TRADE_ID, bindingId: BINDING_ID, reference: 'T-1042', bookId: BOOK_ID, curveCode: 'NG_HH'},
  {kind: 'trade', tradeId: TRADE_ID, bindingId: null, reference: 'T-1043', bookId: BOOK_ID, curveCode: null},
  {kind: 'book', bookId: BOOK_ID, portfolioId: PORTFOLIO_ID},
  {kind: 'book', bookId: BOOK_ID, portfolioId: null},
  {kind: 'curve', curveCode: 'PJM_WEST_HUB'},
  {kind: 'iso_node', isoMarketCode: 'PJM', nodeId: NODE_ID},
  {kind: 'iso_auction', isoMarketCode: 'PJM', auctionId: AUCTION_ID},
  {kind: 'party', partyId: PARTY_ID, partyKind: 'counterparty'},
  {kind: 'party', partyId: PARTY_ID, partyKind: 'legal_entity'},
  {kind: 'clear'},
];

test('every valid typed selection signal parses cleanly and returns a fresh cloned copy', () => {
  assert.deepEqual(channelIds, ['a', 'b', 'c', 'd']);
  for (const sig of validSignals) {
    const parsed = parseSelectionSignal(sig);
    assert.deepEqual(parsed, sig);
    assert.notEqual(parsed, sig);
  }
});

test('financial figures, extra keys, bad UUIDs, control chars, and non-plain objects are refused', () => {
  assert.throws(() => parseSelectionSignal({kind: 'trade', tradeId: TRADE_ID, bindingId: null, reference: 'T-1', bookId: BOOK_ID, curveCode: null, pv: '100'}));
  assert.throws(() => parseSelectionSignal({kind: 'curve', curveCode: 'NG_HH', price: 3.12}));
  assert.throws(() => parseSelectionSignal({kind: 'book', bookId: 'not-a-uuid', portfolioId: null}));
  assert.throws(() => parseSelectionSignal({kind: 'trade', tradeId: '00000000-0000-0000-0000-000000000000', bindingId: null, reference: 'T-1', bookId: BOOK_ID, curveCode: null}));
  assert.throws(() => parseSelectionSignal({kind: 'curve', curveCode: 'BAD\nCURVE'}));
  assert.throws(() => parseSelectionSignal({kind: 'curve', curveCode: ''}));
  assert.throws(() => parseSelectionSignal({kind: 'party', partyId: PARTY_ID, partyKind: 'broker'}));
  assert.throws(() => parseSelectionSignal({kind: 'clear', extra: true}));
  assert.throws(() => parseSelectionSignal({kind: 'pnl', value: '50'}));
  assert.throws(() => parseSelectionSignal(null));
  assert.throws(() => parseSelectionSignal(new Date()));
  class Weird { kind = 'clear'; }
  assert.throws(() => parseSelectionSignal(new Weird()));
});

test('selection wire messages enforce version 1, exact session, valid channel, and strict shape', () => {
  const validMsg = {
    v: 1,
    session: SESSION,
    windowId: 'win-1',
    channel: 'a',
    sourcePanelId: 'positions',
    signal: {kind: 'curve', curveCode: 'NG_HH'},
  };
  assert.deepEqual(readSelectionMessage(validMsg, SESSION), validMsg);
  assert.throws(() => readSelectionMessage({...validMsg, session: 'other-session'}, SESSION));
  assert.throws(() => readSelectionMessage({...validMsg, v: 2}, SESSION));
  assert.throws(() => readSelectionMessage({...validMsg, channel: 'e'}, SESSION));
  assert.throws(() => readSelectionMessage({...validMsg, sourcePanelId: ''}, SESSION));
  assert.throws(() => readSelectionMessage({...validMsg, extra: 'nope'}, SESSION));
  assert.throws(() => readSelectionMessage({...validMsg, signal: {kind: 'curve', curveCode: 'NG_HH', mark: '1.2'}}, SESSION));
});

test('selection bus delivers across same-channel panels, prevents self-echo, isolates channels, and bridges BroadcastChannel by session', () => {
  const channels = new Map();
  class FakeBroadcastChannel {
    constructor(name) {
      this.name = name;
      this.onmessage = null;
      this.closed = false;
      if (!channels.has(name)) channels.set(name, new Set());
      channels.get(name).add(this);
    }
    postMessage(data) {
      if (this.closed) throw new Error('closed');
      for (const peer of channels.get(this.name) ?? []) {
        if (peer !== this && !peer.closed && peer.onmessage) peer.onmessage({data});
      }
    }
    close() {
      this.closed = true;
      channels.get(this.name)?.delete(this);
    }
  }
  const origBC = globalThis.BroadcastChannel;
  globalThis.BroadcastChannel = FakeBroadcastChannel;
  try {
    const busA = createSelectionBus(SESSION, 'win-main');
    const busB = createSelectionBus(SESSION, 'win-popout');
    const busForeign = createSelectionBus('other-session', 'win-other');

    const receivedPanelA = [];
    const receivedPanelB = [];
    const receivedChannelB = [];
    const receivedPopout = [];
    const receivedForeign = [];

    busA.subscribe('a', 'positions', sig => receivedPanelA.push(sig));
    busA.subscribe('a', 'curves', sig => receivedPanelB.push(sig));
    busA.subscribe('b', 'iso', sig => receivedChannelB.push(sig));
    busB.subscribe('a', 'popout-curves', sig => receivedPopout.push(sig));
    busForeign.subscribe('a', 'foreign', sig => receivedForeign.push(sig));

    const sig = {kind: 'curve', curveCode: 'NG_HH'};
    busA.publish('a', 'positions', sig);

    assert.equal(receivedPanelA.length, 0, 'source panel does not echo to itself');
    assert.deepEqual(receivedPanelB, [sig], 'sibling on channel a receives signal');
    assert.equal(receivedChannelB.length, 0, 'channel b stays isolated');
    assert.deepEqual(receivedPopout, [sig], 'same-session second window receives signal');
    assert.equal(receivedForeign.length, 0, 'different session never receives signal');
    assert.deepEqual(busA.latest('a'), sig);

    // Clearing a channel resets latest() to null and notifies subscribers.
    busA.publish('a', 'toolbar', {kind: 'clear'});
    assert.equal(busA.latest('a'), null);
    assert.deepEqual(receivedPanelB.at(-1), {kind: 'clear'});

    // Closing destroys the BroadcastChannel cleanly.
    busA.destroy();
    busB.destroy();
    busForeign.destroy();
    assert.equal(channels.get('openetrm-selection')?.size ?? 0, 0);
  } finally {
    globalThis.BroadcastChannel = origBC;
  }
});

test('selection signals normalize UUIDs to lowercase, deliver remote messages matching local panelIds, and flush re-entrant publishes in FIFO order', () => {
  const upperTrade = 'AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE';
  const upperBook = '11111111-2222-4333-8444-555555555555';
  const parsed = parseSelectionSignal({
    kind: 'trade',
    tradeId: upperTrade,
    bindingId: null,
    reference: 'T-9',
    bookId: upperBook,
    curveCode: null,
  });
  assert.equal(parsed.tradeId, upperTrade.toLowerCase());
  assert.equal(parsed.bookId, upperBook.toLowerCase());

  const channels = new Map();
  class FakeBroadcastChannel {
    constructor(name) {
      this.name = name;
      this.onmessage = null;
      this.closed = false;
      if (!channels.has(name)) channels.set(name, new Set());
      channels.get(name).add(this);
    }
    postMessage(data) {
      for (const peer of channels.get(this.name) ?? []) {
        if (peer !== this && !peer.closed && peer.onmessage) peer.onmessage({data});
      }
    }
    close() {
      this.closed = true;
      channels.get(this.name)?.delete(this);
    }
  }
  const origBC = globalThis.BroadcastChannel;
  globalThis.BroadcastChannel = FakeBroadcastChannel;
  try {
    const win1 = createSelectionBus(SESSION, 'win-1');
    const win2 = createSelectionBus(SESSION, 'win-2');
    const win2Received = [];
    // Same panelId ("blotter") in a second window MUST still receive remote signals from win-1's "blotter".
    win2.subscribe('a', 'blotter', sig => win2Received.push(sig));
    win1.publish('a', 'blotter', {kind: 'curve', curveCode: 'NG_HH'});
    assert.deepEqual(win2Received, [{kind: 'curve', curveCode: 'NG_HH'}]);

    // Re-entrant publish inside a subscriber delivers strictly in FIFO causal order and stops cyclic cascades cleanly.
    const order = [];
    const localBus = createSelectionBus(null);
    let hops = 0;
    localBus.onAny((_ch, sig) => order.push(`any:${sig.kind === 'curve' ? sig.curveCode : sig.kind}`));
    localBus.subscribe('a', 'p1', sig => {
      order.push(`p1:${sig.kind === 'curve' ? sig.curveCode : sig.kind}`);
      if (sig.kind === 'curve' && sig.curveCode === 'FIRST') {
        localBus.publish('a', 'p1', {kind: 'curve', curveCode: 'SECOND'});
      }
    });
    localBus.subscribe('a', 'p2', sig => {
      order.push(`p2:${sig.kind === 'curve' ? sig.curveCode : sig.kind}`);
      if (sig.kind === 'curve' && sig.curveCode === 'LOOP' && ++hops < 50) {
        localBus.publish('a', 'p2', {kind: 'curve', curveCode: 'LOOP_B'});
      }
    });
    localBus.subscribe('a', 'p3', sig => {
      if (sig.kind === 'curve' && sig.curveCode === 'LOOP_B' && ++hops < 50) {
        localBus.publish('a', 'p3', {kind: 'curve', curveCode: 'LOOP'});
      }
    });
    localBus.publish('a', 'src', {kind: 'curve', curveCode: 'FIRST'});
    assert.deepEqual(order, ['any:FIRST', 'p1:FIRST', 'p2:FIRST', 'any:SECOND', 'p2:SECOND']);
    // Cyclic ping-pong is bounded by the FIFO queue limit rather than overflowing the stack.
    localBus.publish('a', 'src', {kind: 'curve', curveCode: 'LOOP'});
    assert.ok(hops <= 17, `expected bounded re-entrant cascade, got ${hops}`);
    localBus.destroy();
    win1.destroy();
    win2.destroy();
  } finally {
    globalThis.BroadcastChannel = origBC;
  }
});
