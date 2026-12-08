import test from 'node:test';
import assert from 'node:assert/strict';
import {
  emptyTradeQuery,
  wholeScopeTradeQuery,
  isWholeBookScope,
  parseTradeQueryV1,
  parseTradeReferenceInput,
  parseSingleTradeReference,
  formatTradeReference,
  summarizeTradeQueryChips,
  removeTradeQueryChip,
  formatTradeQuerySummary,
  formatOmittedProductsNotice,
  readTradeQueryCoverage,
} from '../dist/trade-query-picker.js';

const bookA = '10000000-0000-0000-0000-000000000001';
const bookB = '20000000-0000-0000-0000-000000000002';
const portA = '30000000-0000-0000-0000-000000000003';
const leA = '40000000-0000-0000-0000-000000000004';
const cpA = '50000000-0000-0000-0000-000000000005';
const traderA = '60000000-0000-0000-0000-000000000006';
const tradeA = '70000000-0000-0000-0000-000000000007';

const syntheticCatalog = {
  books: [
    { id: bookA, name: 'Alpha Desk', portfolioId: portA, portfolio: 'North Portfolio' },
    { id: bookB, name: 'Beta Desk', portfolioId: portA, portfolio: 'North Portfolio' },
  ],
  portfolios: [{ id: portA, name: 'North Portfolio' }],
  legalEntities: [{ id: leA, code: 'SYN-LE', name: 'Synthetic Legal Entity' }],
  counterparties: [{ id: cpA, code: 'SYN-CP', name: 'Synthetic Counterparty' }],
  traders: [{ id: traderA, code: 'TRD-1', name: 'Alex Rivera' }],
  commodities: [
    { code: 'synth_a', name: 'Synthetic Commodity A' },
    { code: 'synth_b', name: 'Synthetic Commodity B' },
  ],
  currencies: [
    { code: 'usd', displayCode: 'USD', name: 'US Dollar' },
    { code: 'eur', displayCode: 'EUR', name: 'Euro' },
  ],
  instrumentTypes: [
    { code: 'future', label: 'Futures', module: 'core', available: true, unavailableReason: null },
    { code: 'financial_swap', label: 'Financial swaps', module: 'core', available: true, unavailableReason: null },
  ],
  lifecycleStatuses: [
    { code: 'active', label: 'Active' },
    { code: 'terminated', label: 'Terminated' },
    { code: 'closed', label: 'Closed' },
    { code: 'expired', label: 'Expired' },
  ],
};

test('emptyTradeQuery and wholeScopeTradeQuery produce canonical whole-book queries', () => {
  const empty = emptyTradeQuery();
  assert.deepEqual(empty, { version: 1, mode: 'query', scope: { portfolioIds: [], bookIds: [] } });
  assert.equal(isWholeBookScope(empty), true);

  const scoped = wholeScopeTradeQuery([bookB, bookA], [portA]);
  assert.deepEqual(scoped, { version: 1, mode: 'query', scope: { portfolioIds: [portA], bookIds: [bookA, bookB] } });
  assert.equal(isWholeBookScope(scoped), true);
});

test('parseTradeQueryV1 validates strict structure and canonicalizes filtered queries', () => {
  const parsed = parseTradeQueryV1({
    version: 1,
    mode: 'query',
    scope: { bookIds: [bookB, bookA], portfolioIds: [portA] },
    filters: {
      instrumentTypes: ['financial_swap', 'future'],
      legalEntityIds: [leA],
      counterpartyIds: [cpA],
      traderIds: [traderA],
      commodities: { op: 'all_in', codes: ['synth_b', 'synth_a'] },
      currencies: ['usd', 'eur'],
      tradeReferences: { op: 'in', values: [12, 3] },
      tradeDate: { from: '2026-01-01', to: '2026-06-30' },
      deliveryWindow: { op: 'overlaps', from: '2026-02-01', to: '2026-12-31' },
      maturityWindow: { from: '2026-03-01' },
      lifecycleStatuses: ['terminated', 'active'],
    },
  });
  assert.equal(isWholeBookScope(parsed), false);
  assert.deepEqual(parsed.scope.bookIds, [bookA, bookB]);
  assert.deepEqual(parsed.filters?.instrumentTypes, ['financial_swap', 'future']);
  assert.deepEqual(parsed.filters?.commodities, { op: 'all_in', codes: ['synth_a', 'synth_b'] });
  assert.deepEqual(parsed.filters?.currencies, ['eur', 'usd']);
  assert.deepEqual(parsed.filters?.tradeReferences, { op: 'in', values: [3, 12] });
  assert.deepEqual(parsed.filters?.lifecycleStatuses, ['active', 'terminated']);

  const explicit = parseTradeQueryV1({
    version: 1,
    mode: 'explicit_trades',
    scope: { portfolioIds: [], bookIds: [bookA] },
    tradeIds: [tradeA],
  });
  assert.equal(isWholeBookScope(explicit), false);
  assert.deepEqual(explicit.tradeIds, [tradeA]);
});

test('parseTradeQueryV1 rejects malformed, unsupported, or conflicting predicates', () => {
  const bad = [
    null,
    {},
    { version: 2, mode: 'query' },
    { version: 1, mode: 'unknown' },
    { version: 1, mode: 'query', extra: true },
    { version: 1, mode: 'query', tradeIds: [tradeA] },
    { version: 1, mode: 'explicit_trades', tradeIds: [] },
    { version: 1, mode: 'explicit_trades', tradeIds: [tradeA], filters: { currencies: ['usd'] } },
    { version: 1, mode: 'query', scope: { bookIds: [bookA, bookA], portfolioIds: [] } },
    { version: 1, mode: 'query', scope: { bookIds: ['not-a-uuid'], portfolioIds: [] } },
    { version: 1, mode: 'query', scope: { bookIds: ['00000000-0000-0000-0000-000000000000'], portfolioIds: [] } },
    { version: 1, mode: 'query', filters: { currencies: ['USD'] } },
    { version: 1, mode: 'query', filters: { commodities: { op: 'bogus', codes: ['synth_a'] } } },
    { version: 1, mode: 'query', filters: { commodities: { op: 'any_in', codes: [] } } },
    { version: 1, mode: 'query', filters: { commodities: { op: 'any_in', codes: ['1bad'] } } },
    { version: 1, mode: 'query', filters: { tradeReferences: { op: 'range', from: 10, to: 5 } } },
    { version: 1, mode: 'query', filters: { tradeReferences: { op: 'range', from: 1, to: 2_147_483_648 } } },
    { version: 1, mode: 'query', filters: { tradeDate: {} } },
    { version: 1, mode: 'query', filters: { tradeDate: { from: '1899-12-31' } } },
    { version: 1, mode: 'query', filters: { tradeDate: { to: '2151-01-01' } } },
    { version: 1, mode: 'query', filters: { tradeDate: { from: '2026-05-01', to: '2026-01-01' } } },
    { version: 1, mode: 'query', filters: { deliveryWindow: { op: 'overlaps', from: '2026-06-01', to: '2026-01-01' } } },
    { version: 1, mode: 'query', filters: { deliveryWindow: { op: 'unknown', from: '2026-01-01', to: '2026-02-01' } } },
    { version: 1, mode: 'query', filters: { lifecycleStatuses: ['unknown_status'] } },
  ];
  for (const candidate of bad) {
    assert.throws(() => parseTradeQueryV1(candidate), (err) => err instanceof Error && err.message.length > 0 && !err.message.includes('snake_case'));
  }
});

test('trade reference input parser handles TR-prefix and plain integers and rejects malformed tokens', () => {
  assert.deepEqual(parseTradeReferenceInput('TR-000012, 3, tr-7'), [3, 7, 12]);
  assert.equal(parseSingleTradeReference('TR-000005'), 5);
  assert.equal(parseSingleTradeReference('42'), 42);
  assert.equal(formatTradeReference(5), 'TR-000005');
  assert.throws(() => parseTradeReferenceInput('TR-0'), /positive/i);
  assert.throws(() => parseTradeReferenceInput('abc'), /trade id/i);
  assert.throws(() => parseTradeReferenceInput('5, TR-000005'), /duplicate/i);
});

test('summarizeTradeQueryChips uses plain practitioner labels without raw UUIDs or snake_case and supports removal', () => {
  const query = parseTradeQueryV1({
    version: 1,
    mode: 'query',
    scope: { portfolioIds: [portA], bookIds: [bookA] },
    filters: {
      instrumentTypes: ['future'],
      counterpartyIds: [cpA],
      commodities: { op: 'all_in', codes: ['synth_a', 'synth_b'] },
      currencies: ['usd'],
      tradeReferences: { op: 'range', from: 1, to: 10 },
      deliveryWindow: { op: 'contained_within', from: '2026-01-01', to: '2026-12-31' },
      lifecycleStatuses: ['active'],
    },
  });
  const chips = summarizeTradeQueryChips(query, syntheticCatalog);
  const text = chips.map((c) => `${c.label}: ${c.value}`).join(' | ');
  assert.ok(text.includes('North Portfolio'));
  assert.ok(text.includes('Alpha Desk'));
  assert.ok(text.includes('Futures'));
  assert.ok(text.includes('Synthetic Counterparty'));
  assert.ok(text.includes('Synthetic Commodity A'));
  assert.ok(text.includes('USD'));
  assert.ok(text.includes('TR-000001'));
  assert.ok(text.includes('TR-000010'));
  assert.ok(text.includes('Contained within'));
  assert.ok(text.includes('Active'));
  assert.ok(!text.includes(bookA), 'Chips must never expose raw book UUIDs');
  assert.ok(!text.includes(cpA), 'Chips must never expose raw counterparty UUIDs');
  assert.ok(!text.includes('contained_within'), 'Chips must never expose raw snake_case wire enums');
  assert.ok(!text.includes('all_in'), 'Chips must never expose raw snake_case commodity op');

  const withoutCurrency = removeTradeQueryChip(query, chips.find((c) => c.kind === 'currency'));
  assert.equal(withoutCurrency.filters?.currencies, undefined);
  assert.deepEqual(withoutCurrency.filters?.instrumentTypes, ['future']);

  const summary = formatTradeQuerySummary(query, syntheticCatalog);
  assert.ok(summary.includes('Futures') && !summary.includes(bookA));
});

test('formatOmittedProductsNotice states omitted product families explicitly in plain language', () => {
  assert.equal(formatOmittedProductsNotice([]), null);
  const notice = formatOmittedProductsNotice([
    { product: 'operating_right', label: 'Operating rights', reason: 'Excluded because your workspace access does not include physical operations access.' },
  ]);
  assert.ok(notice?.includes('Operating rights'));
  assert.ok(notice?.includes('physical operations access'));
  assert.ok(!notice?.includes('operating_right'));
});

test('readTradeQueryCoverage validates backend totalMatchedTrades contract', () => {
  const valid = readTradeQueryCoverage({
    predicateDigest: 'future | usd',
    resolvedSetSha256: 'abc123',
    isWholeBookScope: false,
    totalMatchedTrades: 4,
    omittedProducts: [{ product: 'operating_right', label: 'Operating rights', reason: 'Excluded.' }],
  });
  assert.equal(valid?.totalMatchedTrades, 4);
  assert.equal(valid?.omittedProducts.length, 1);

  const wrongField = readTradeQueryCoverage({
    predicateDigest: 'future',
    resolvedSetSha256: 'abc123',
    isWholeBookScope: false,
    matchedCount: 4,
    omittedProducts: [],
  });
  assert.equal(wrongField, undefined);
});
