// Actual local deletion from each rendered owner page while the peer is offline.
const fs = require('fs');
const path = require('path');
const { safeFailure } = require('./safe_failure');
const { execFileSync } = require('child_process');
const { product, record, jsonRequest, login, account, visualMatrix, identifiers, state, root, fixture } = require('./browser_pair');
const { chromium, expect } = require(path.join(root, 'browser/node_modules/@playwright/test'));
const { control } = require('./business_pair');
const launcher = path.join(__dirname, 'native_pair.py');
function native(...args) { return execFileSync('python3', [launcher, ...args], { env: process.env, timeout: 120000, encoding: 'utf8' }); }
function counts() { return JSON.parse(native('counts')); }
async function deleteLocal(page, context, entry, expected) {
  await account(page, entry);
  const rows = await jsonRequest(context, entry, '/api/v1/admin/system-connections');
  expect(rows.length, 'Each owner must delete an actual persisted local connection from its rendered page').toBeGreaterThan(0);
  for (const row of rows) {
    const card = page.getByTestId(identifiers[entry.name].row).filter({ hasText: row.mapping?.name || row.peer.product });
    await expect(card.getByTestId(identifiers[entry.name].delete)).toBeEnabled();
    await card.getByTestId(identifiers[entry.name].delete).click();
    const confirmation = page.getByRole('dialog').getByTestId(entry.name === 'netratel'
      ? 'confirm-connection-delete' : 'confirm-system-connection-delete');
    await expect(confirmation).toBeVisible();
    await confirmation.click();
    await expect(card).toHaveCount(0);
    const route = '/api/v1/admin/system-connections/' + encodeURIComponent(row.pairId)
      + (row.mapping ? '/mappings/' + row.mapping.id : '');
    // A repeated local DELETE uses the real owner cookie and is harmless.
    const repeated = await context.request.delete(entry.web + route, { headers: { Origin: entry.web, 'X-Requested-With': 'XMLHttpRequest', 'X-NetRatel-Account-Request': '1' } });
    expect([200, 204, 404]).toContain(repeated.status());
  }
  expect(await jsonRequest(context, entry, '/api/v1/admin/system-connections')).toEqual([]);
  expect(counts()).toEqual(expected);
  await expect(page.getByTestId('generate-pairing-code')).toBeEnabled();
  await expect(page.getByTestId(identifiers[entry.name].create)).toBeEnabled();
  if (entry.name === 'rateldesk') {
    const refresh = page.getByRole('button', { name: 'Refresh connections', exact: true });
    await expect(refresh).toBeEnabled();
    await refresh.click();
    await expect(page.getByTestId(identifiers[entry.name].row)).toHaveCount(0);
    await expect(page.getByTestId('generate-pairing-code')).toBeEnabled();
    await expect(page.getByTestId(identifiers[entry.name].create)).toBeEnabled();
    await expect(refresh).toBeEnabled();
    expect(await jsonRequest(context, entry, '/api/v1/admin/system-connections')).toEqual([]);
    expect(counts()).toEqual(expected);
  }
  await visualMatrix(page, entry.name + '-deleted-peer-offline');
}
async function main() {
  const browser = await chromium.launch({ headless: true });
  try {
    const context = await browser.newContext({ ignoreHTTPSErrors: !!state.products.netratel.publicWebOrigin });
    const nr = product('netratel'), rd = product('rateldesk');
    const nrPage = await context.newPage(), rdPage = await context.newPage();
    nrPage.setDefaultTimeout(25000); rdPage.setDefaultTimeout(25000);
    await login(nrPage, nr); await login(rdPage, rd);
    const baseline = counts();
    const traceability = process.env.PAIRING_AUTOMATION_TRACEABILITY === '1';
    const sensors = process.env.PAIRING_AUTHORED_REPORTS === '1' ? 2 : 0;
    expect(baseline.incidentCount).toBe(sensors + (traceability ? 3 : 2));
    expect(baseline.receiptCount).toBe(sensors + (traceability ? 2 : 1));
    // Existing three paths plus four rendered self-service parent/child pairs
    // and the timeout scenario's dependent manual task remain in history.
    expect(baseline.jobRunCount).toBe(traceability ? 15 : 13); expect(baseline.taskCount).toBe(traceability ? 9 : 8);
    const activeCredential = await control('cached-receiver-status');
    expect(activeCredential.status, 'The exact cached business credential must be accepted immediately before deletion').toBe(200);
    expect(counts(), 'Exact committed replay must preserve all business counts before deletion').toEqual(baseline);
    expect(Number.isSafeInteger(activeCredential.expiresAtUnixSeconds)).toBe(true);
    expect(activeCredential.expiresAtUnixSeconds).toBeGreaterThan(Math.floor(Date.now() / 1000));
    expect(activeCredential.credentialSha256).toMatch(/^[0-9a-f]{64}$/);
    native('stop', 'rateldesk');
    await deleteLocal(nrPage, context, nr, baseline);
    native('stop', 'netratel');
    native('restart', 'rateldesk');
    await account(rdPage, rd);
    await deleteLocal(rdPage, context, rd, baseline);
    native('restart', 'netratel');
    await account(nrPage, nr);
    expect(await jsonRequest(context, nr, '/api/v1/admin/system-connections')).toEqual([]);
    expect(await jsonRequest(context, rd, '/api/v1/admin/system-connections')).toEqual([]);
    const cached = await control('cached-receiver-status');
    expect(cached.credentialSha256).toBe(activeCredential.credentialSha256);
    expect(cached.expiresAtUnixSeconds).toBe(activeCredential.expiresAtUnixSeconds);
    expect(cached.expiresAtUnixSeconds, 'The original credential must still be unexpired when durable deletion denies it').toBeGreaterThan(Math.floor(Date.now() / 1000));
    expect([401, 403, 404, 410]).toContain(cached.status);
    expect(counts()).toEqual(baseline);
    record('deleteWhilePeerOffline', 'passed', { bothLocalPages: true, repeatedDeleteHarmless: true, historyPreserved: true, cachedBusinessCredentialDenied: true, unexpiredCredentialRevoked: true });
    await context.close();
  } finally { await browser.close(); }
}
main().catch(error => { record('deleteWhilePeerOffline', 'failed', { ...safeFailure(error) }); process.exitCode = 1; });
