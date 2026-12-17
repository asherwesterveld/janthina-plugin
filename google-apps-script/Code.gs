/** @OnlyCurrentDoc */
// Google Apps Script Web App for two-way sync with Jellyfin.Plugin.Janthina
// @OnlyCurrentDoc restricts OAuth permissions strictly to THIS spreadsheet only.
// Setup:
// 1. Open your Google Sheet -> Extensions -> Apps Script -> paste this file.
// 2. Optionally set SECRET below to match "Google Sheets Webhook Secret" in Jellyfin.
// 3. Deploy -> New deployment -> Web app -> Execute as: Me, Who has access: Anyone.
// 4. Copy the Web App URL into Jellyfin -> Dashboard -> Plugins -> Janthina.

const SECRET = ''; // Optional shared secret
const SHEET_NAME = 'Requests';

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
  'Updated'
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

function doGet(e) {
  const params = (e && e.parameter) || {};
  if (!checkSecret_(params.secret || '')) {
    return jsonOut_({ error: 'unauthorized' });
  }
  const sheet = getOrCreateSheet_();
  const rows = sheet.getDataRange().getValues();
  const statuses = {};
  for (let i = 1; i < rows.length; i++) {
    const id = String(rows[i][0] || '').trim();
    const status = String(rows[i][7] || '').trim().toLowerCase();
    if (id && status) {
      statuses[id] = status;
    }
  }
  return jsonOut_({ statuses });
}

function doPost(e) {
  const body = JSON.parse((e && e.postData && e.postData.contents) || '{}');
  if (!checkSecret_(body.secret || '')) {
    return jsonOut_({ error: 'unauthorized' });
  }

  const lock = LockService.getScriptLock();
  lock.waitLock(10000);
  try {
    const sheet = getOrCreateSheet_();
    const rows = sheet.getDataRange().getValues();

    if (body.action === 'list') {
      const statuses = {};
      for (let i = 1; i < rows.length; i++) {
        const id = String(rows[i][0] || '').trim();
        const status = String(rows[i][7] || '').trim().toLowerCase();
        if (id && status) {
          statuses[id] = status;
        }
      }
      return jsonOut_({ statuses });
    }

    if (body.action === 'delete' && body.id) {
      for (let i = rows.length - 1; i >= 1; i--) {
        if (String(rows[i][0]) === String(body.id)) {
          sheet.deleteRow(i + 1);
        }
      }
      return jsonOut_({ ok: true });
    }

    const req = body.request;
    if (!req || !req.id) {
      return jsonOut_({ error: 'missing request' });
    }

    const rowValues = [
      safeCell_(req.id),
      safeCell_(req.username || ''),
      safeCell_(req.title || ''),
      safeCell_(req.artist || ''),
      safeCell_(req.album || ''),
      safeCell_(req.kind || 'music'),
      safeCell_(req.notes || ''),
      safeCell_(req.status || 'pending'),
      req.createdAt ? new Date(req.createdAt).toISOString() : '',
      req.updatedAt ? new Date(req.updatedAt).toISOString() : ''
    ];

    for (let i = 1; i < rows.length; i++) {
      if (String(rows[i][0]) === String(req.id)) {
        sheet.getRange(i + 1, 1, 1, rowValues.length).setValues([rowValues]);
        return jsonOut_({ ok: true, updated: true });
      }
    }

    sheet.appendRow(rowValues);
    return jsonOut_({ ok: true, created: true });
  } finally {
    lock.releaseLock();
  }
}
