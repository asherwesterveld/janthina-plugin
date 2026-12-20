/** @OnlyCurrentDoc */
// Google Apps Script Web App for two-way sync with Jellyfin.Plugin.Janthina
// @OnlyCurrentDoc restricts OAuth permissions strictly to THIS spreadsheet only.
// Setup:
// 1. Open your Google Sheet -> Extensions -> Apps Script -> paste this file.
// 2. Set a non-empty SECRET below to match "Google Sheets Webhook Secret" in Jellyfin.
// 3. Deploy -> New deployment -> Web app -> Execute as: Me, Who has access: Anyone.
// 4. Copy the Web App URL into Jellyfin -> Dashboard -> Plugins -> Janthina.

const SECRET = ''; // Required shared secret
const SHEET_NAME = 'Requests';
const DELETED_SHEET_NAME = 'Janthina Deleted Request IDs';
const STATUS_COLUMN = 7; // zero-based array index
const REVISION_COLUMN = 10;

const HEADERS = [
  'ID',
  'User',
  'Title',
  'Artist',
  'Album',
  'Kind',
  'Notes',
  'Status',
  'Created',
  'Updated',
  'Janthina revision',
  'Sheet edit revision',
  'Last observed status'
];

function setupDropdowns() {
  getOrCreateSheet_();
}

function getOrCreateSheet_() {
  const ss = SpreadsheetApp.getActiveSpreadsheet();
  let sheet = ss.getSheetByName(SHEET_NAME);
  if (!sheet) {
    sheet = ss.insertSheet(SHEET_NAME);
  }
  if (sheet.getLastRow() === 0) {
    sheet.appendRow(HEADERS);
    sheet.setFrozenRows(1);
    applyValidations_(sheet);
  } else {
    // Ensure headers & dropdowns stay up to date when upgrading.
    sheet.getRange(1, 1, 1, HEADERS.length).setValues([HEADERS]);
    applyValidations_(sheet);
  }
  return sheet;
}

function applyValidations_(sheet) {
  const kindRule = SpreadsheetApp.newDataValidation()
    .requireValueInList(['music', 'album', 'artist', 'audiobook', 'podcast'], true)
    .setAllowInvalid(false)
    .build();
  sheet.getRange('F2:F1000').setDataValidation(kindRule);

  const statusRule = SpreadsheetApp.newDataValidation()
    .requireValueInList(['pending', 'fulfilled', 'rejected'], true)
    .setAllowInvalid(false)
    .build();
  const statusRange = sheet.getRange('H2:H1000');
  statusRange.setDataValidation(statusRule);

  const rules = [
    SpreadsheetApp.newConditionalFormatRule()
      .whenTextEqualTo('fulfilled')
      .setBackground('#d9ead3')
      .setFontColor('#274e13')
      .setRanges([statusRange])
      .build(),
    SpreadsheetApp.newConditionalFormatRule()
      .whenTextEqualTo('rejected')
      .setBackground('#f4cccc')
      .setFontColor('#660000')
      .setRanges([statusRange])
      .build(),
    SpreadsheetApp.newConditionalFormatRule()
      .whenTextEqualTo('pending')
      .setBackground('#fff2cc')
      .setFontColor('#7f6000')
      .setRanges([statusRange])
      .build()
  ];
  sheet.setConditionalFormatRules(rules);
}

function checkSecret_(provided) {
  return Boolean(SECRET) && provided === SECRET;
}

function safeCell_(val) {
  const s = String(val ?? '');
  if (s.length > 0 && /^[=+\-@\t\r]/.test(s)) {
    return "'" + s;
  }
  return s;
}

function jsonOut_(obj) {
  return ContentService
    .createTextOutput(JSON.stringify(obj))
    .setMimeType(ContentService.MimeType.JSON);
}

function status_(value) {
  return String(value ?? '').trim().toLowerCase();
}

function validStatus_(value) {
  return ['pending', 'fulfilled', 'rejected'].includes(value);
}

function revision_(value) {
  return Number.isSafeInteger(value) && value > 0 ? value : 0;
}

function sheetStatuses_(sheet, rows) {
  const statuses = Object.create(null);
  const ids = new Set();
  for (let i = 1; i < rows.length; i++) {
    const id = String(rows[i][0] || '');
    if (!id) continue;
    if (ids.has(id)) return { error: 'duplicate request id' };
    ids.add(id);
  }
  for (let i = 1; i < rows.length; i++) {
    const row = rows[i];
    const id = String(row[0] || '');
    const revision = revision_(row[REVISION_COLUMN]);
    if (!id || !revision) continue; // Legacy rows have no trustworthy baseline.
    const status = status_(row[STATUS_COLUMN]);
    let editRevision = revision_(row[REVISION_COLUMN + 1]);
    if (validStatus_(status) && status !== row[REVISION_COLUMN + 2]) {
      editRevision++;
      // Never write the editable Status cell while recording an observation.
      sheet.getRange(i + 1, REVISION_COLUMN + 2, 1, 2).setValues([[editRevision, status]]);
    }
    statuses[id] = { status, revision, editRevision };
  }
  return { ok: true, statuses };
}

function doPost(e) {
  let body;
  try {
    body = JSON.parse((e && e.postData && e.postData.contents) || '{}');
  } catch (_) {
    return jsonOut_({ error: 'invalid JSON' });
  }
  if (!checkSecret_(body?.secret || '')) return jsonOut_({ error: 'unauthorized' });
  if (!['sync-list', 'sync-upsert', 'sync-delete'].includes(body.action)) {
    return jsonOut_({ error: 'unsupported action' });
  }

  const lock = LockService.getScriptLock();
  lock.waitLock(10000);
  try {
    const sheet = getOrCreateSheet_();
    const rows = sheet.getDataRange().getValues();
    if (body.action === 'sync-list') return jsonOut_(sheetStatuses_(sheet, rows));

    const req = body.item;
    const id = body.action === 'sync-delete' ? body.id : req?.id;
    if (typeof id !== 'string' || !id) return jsonOut_({ error: 'missing id' });

    const ss = SpreadsheetApp.getActiveSpreadsheet();
    let deletedSheet = ss.getSheetByName(DELETED_SHEET_NAME);
    const wasDeleted = deletedSheet?.getDataRange().getValues().some(row => String(row[0]) === id);
    const matches = [];
    for (let i = 1; i < rows.length; i++) {
      if (String(rows[i][0]) === id) matches.push(i);
    }

    if (body.action === 'sync-delete') {
      // A timed-out older upsert can arrive after deletion. Keep only its ID as a fence.
      if (!deletedSheet) {
        deletedSheet = ss.insertSheet(DELETED_SHEET_NAME);
        deletedSheet.hideSheet();
      }
      if (!wasDeleted) deletedSheet.appendRow([safeCell_(id)]);
      for (const i of matches.reverse()) sheet.deleteRow(i + 1);
      return jsonOut_({ ok: true });
    }

    const revision = revision_(body.revision);
    const status = status_(req?.status);
    if (!revision || !validStatus_(status) || wasDeleted || matches.length > 1) {
      return jsonOut_({ error: 'invalid request revision, status, or id' });
    }

    const index = matches[0];
    const currentRevision = index === undefined ? 0 : revision_(rows[index][REVISION_COLUMN]);
    if (currentRevision > revision) return jsonOut_({ error: 'stale request' });
    if (currentRevision === revision) return jsonOut_({ ok: true }); // Lost acknowledgement; don't overwrite a Sheet edit.

    const rowValues = [
      safeCell_(id),
      safeCell_(req.username || ''),
      safeCell_(req.title || ''),
      safeCell_(req.artist || ''),
      safeCell_(req.album || ''),
      safeCell_(req.kind || 'music'),
      safeCell_(req.notes || ''),
      status,
      req.createdAt ? new Date(req.createdAt).toISOString() : '',
      req.updatedAt ? new Date(req.updatedAt).toISOString() : '',
      revision,
      revision_(body.editRevision),
      status
    ];
    if (index === undefined) sheet.appendRow(rowValues);
    else if (currentRevision >= (revision_(body.statusRevision) || revision)) {
      // A metadata push must not touch Status or its observation counters.
      sheet.getRange(index + 1, 1, 1, STATUS_COLUMN).setValues([rowValues.slice(0, STATUS_COLUMN)]);
      sheet.getRange(index + 1, STATUS_COLUMN + 2, 1, 3).setValues([rowValues.slice(8, 11)]);
    } else {
      sheet.getRange(index + 1, 1, 1, rowValues.length).setValues([rowValues]);
    }
    return jsonOut_({ ok: true });
  } finally {
    try {
      SpreadsheetApp.flush();
    } finally {
      lock.releaseLock();
    }
  }
}
