// Google Apps Script Web App for two-way sync with Jellyfin.Plugin.Janthina
// Setup:
// 1. Open a Google Sheet -> Extensions -> Apps Script -> paste this file.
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
  'Updated',
  'SourceURL'
];

function getOrCreateSheet_() {
  const ss = SpreadsheetApp.getActiveSpreadsheet();
  let sheet = ss.getSheetByName(SHEET_NAME);
  if (!sheet) {
    sheet = ss.insertSheet(SHEET_NAME);
  }
  if (sheet.getLastRow() === 0) {
    sheet.appendRow(HEADERS);
    sheet.setFrozenRows(1);
  }
  return sheet;
}

function checkSecret_(provided) {
  return !SECRET || provided === SECRET;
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

  const sheet = getOrCreateSheet_();
  const rows = sheet.getDataRange().getValues();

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
    req.id,
    req.username || '',
    req.title || '',
    req.artist || '',
    req.album || '',
    req.kind || 'music',
    req.notes || '',
    req.status || 'pending',
    req.createdAt ? new Date(req.createdAt).toISOString() : '',
    req.updatedAt ? new Date(req.updatedAt).toISOString() : '',
    req.sourceUrl || ''
  ];

  for (let i = 1; i < rows.length; i++) {
    if (String(rows[i][0]) === String(req.id)) {
      sheet.getRange(i + 1, 1, 1, rowValues.length).setValues([rowValues]);
      return jsonOut_({ ok: true, updated: true });
    }
  }

  sheet.appendRow(rowValues);
  return jsonOut_({ ok: true, created: true });
}
