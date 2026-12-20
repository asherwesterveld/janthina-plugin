const { strict: assert } = require('node:assert');
const { readFileSync } = require('node:fs');
const { test } = require('node:test');
const vm = require('node:vm');

function fixture() {
  const tabs = new Map();
  function insertSheet(name) {
    const rows = [];
    const sheet = {
      rows, appendRow: row => rows.push([...row]), deleteRow: row => rows.splice(row - 1, 1),
      getLastRow: () => rows.length, getDataRange: () => ({ getValues: () => rows.map(row => [...row]) }),
      setFrozenRows() {}, setConditionalFormatRules() {}, hideSheet() {},
      getRange(row, col) {
        return { getValue: () => rows[row - 1]?.[col - 1], setDataValidation() {}, setValues: ([values]) => {
          rows[row - 1] ??= [];
          values.forEach((value, i) => { rows[row - 1][col - 1 + i] = value; });
        } };
      }
    };
    tabs.set(name, sheet);
    return sheet;
  }
  const builder = new Proxy({}, { get: (_, prop) => prop === 'build' ? () => ({}) : () => builder });
  const context = vm.createContext({
    SpreadsheetApp: {
      getActiveSpreadsheet: () => ({ getSheetByName: name => tabs.get(name), insertSheet }),
      newDataValidation: () => builder, newConditionalFormatRule: () => builder, flush() {}
    },
    ContentService: { MimeType: { JSON: 'json' }, createTextOutput: text => ({ setMimeType: () => text }) },
    LockService: { getScriptLock: () => ({ waitLock() {}, releaseLock() {} }) }
  });
  vm.runInContext(readFileSync(`${__dirname}/Code.gs`, 'utf8').replace("const SECRET = '';", "const SECRET = 'fixture';"), context);
  const post = (action, fields = {}) => JSON.parse(context.doPost({ postData: { contents: JSON.stringify({ secret: 'fixture', action, ...fields }) } }));
  const list = () => post('sync-list').statuses;
  const upsert = (revision, status = 'pending', editRevision = 0) => post('sync-upsert', {
    revision, editRevision, item: { id: 'a', title: '=6+7', status }
  });
  const sheet = () => tabs.get('Requests').rows;
  return { post, list, upsert, sheet };
}

test('valid edits get increasing revisions without rewriting Status', () => {
  const { upsert, list, sheet } = fixture();
  assert.equal(upsert(1).ok, true);
  assert.equal(sheet()[1][2], "'=6+7");
  sheet()[1][7] = ' Fulfilled ';
  assert.deepEqual(list().a, { status: 'fulfilled', revision: 1, editRevision: 1 });
  assert.equal(sheet()[1][7], ' Fulfilled ');
  assert.equal(list().a.editRevision, 1);
  sheet()[1][7] = 'invalid';
  assert.equal(list().a.editRevision, 1);
  sheet()[1][7] = 'pending';
  assert.deepEqual(list().a, { status: 'pending', revision: 1, editRevision: 2 });
});

test('retry after a lost acknowledgement or stale write preserves intervening Sheet edits', () => {
  const { upsert, list, sheet } = fixture();
  assert.equal(upsert(2).ok, true);
  sheet()[1][7] = 'rejected';
  assert.equal(upsert(2).ok, true);
  assert.notEqual(upsert(1).ok, true);
  assert.deepEqual(list().a, { status: 'rejected', revision: 2, editRevision: 1 });
});

test('recreating a missing row retains the imported edit sequence', () => {
  const { upsert, list, sheet } = fixture();
  assert.equal(upsert(1, 'fulfilled', 4).ok, true);
  sheet()[1][7] = 'rejected';
  assert.equal(list().a.editRevision, 5);
});

test('a successful delete is idempotent and rejects delayed upserts', () => {
  const { upsert, list, post } = fixture();
  assert.equal(upsert(1).ok, true);
  assert.equal(post('sync-delete', { id: 'a' }).ok, true);
  assert.equal(post('sync-delete', { id: 'a' }).ok, true);
  assert.notEqual(upsert(1).ok, true);
  assert.deepEqual(list(), {});
});

test('an unauthorized or old plugin does not write the versioned sheet', () => {
  const { post, upsert, sheet } = fixture();
  assert.equal(upsert(1).ok, true);
  assert.notEqual(post('upsert', { request: { id: 'a', status: 'rejected' } }).ok, true);
  assert.notEqual(post('sync-delete', { id: 'a', secret: '' }).ok, true);
  assert.equal(sheet()[1][7], 'pending');
});

test('metadata pushes preserve an unseen status; explicit admin status overrides it', () => {
  const { upsert, post, list, sheet } = fixture();
  upsert(1);
  sheet()[1][7] = 'fulfilled';
  const item = { id: 'a', title: 'new', status: 'pending' };
  assert.equal(post('sync-upsert', { item, revision: 2, statusRevision: 1 }).ok, true);
  assert.equal(sheet()[1][2], 'new');
  assert.deepEqual(list().a, { status: 'fulfilled', revision: 2, editRevision: 1 });
  assert.equal(post('sync-upsert', { item, revision: 4, statusRevision: 3 }).ok, true);
  assert.deepEqual(list().a, { status: 'pending', revision: 4, editRevision: 0 });
});
