// Real authenticated Web circuits and API requests. Never emit credentials or response bodies.
const fs = require('node:fs');
const path = require('node:path');
const { product, jsonRequest, login, account, identifiers, fixture, root, record, selectChoice } = require('./browser_pair');
const { chromium, expect } = require(path.join(root, 'browser/node_modules/@playwright/test'));
const nr = product('netratel');
const rd = product('rateldesk');
const admin = '/api/v1/admin/system-connections';
const routeFile = path.join(fixture, 'route.json');
const journal = () => fs.readFileSync(path.join(fixture, 'ingress.jsonl'), 'utf8').trim().split('\n').map(line => JSON.parse(line));
const call = (page, entry, suffix, data, method) => jsonRequest(page.context(), entry, admin + suffix, data, method);
// Match only structured pairing fields. Never include raw log lines in a test receipt.
function events(log, match) {
  return fs.readFileSync(log, 'utf8').split('\n').flatMap(line => {
    try {
      const row = JSON.parse(line);
      return row?.Replica && match(row) ? [row] : [];
    } catch { return []; }
  });
}
let stage = 'startup';
function route(replica, fault, target) {
  fs.writeFileSync(routeFile + '.tmp', JSON.stringify({ replica, fault, target }), { mode: 0o600 });
  fs.renameSync(routeFile + '.tmp', routeFile);
}
async function discovery(page, from, to, replica) {
  route(replica);
  const result = await call(page, from, '/discovery-check', { address: to.web }, 'POST');
  expect(result.webOrigin).toBe(to.web);
  expect(result.apiOrigin).toBe(to.publicApiOrigin);
  expect(result.identityHash).toMatch(/^[0-9a-f]{64}$/);
  return result;
}
async function recover(page, from, other, to, name) {
  stage = from.name + '-before-submission';
  const ids = identifiers[from.name];
  const { code } = await call(other, to, '/code', {}, 'POST');
  await account(page, from);
  await page.getByTestId(ids.create).click();
  const form = page.getByTestId(ids.pairForm);
  await form.getByLabel('Address', { exact: true }).fill(to.web);
  await form.getByLabel('Pairing code', { exact: true }).fill(code);
  const click = () => page.getByTestId('pair-and-connect').click();
  const error = page.getByTestId(ids.error);
  route(1, 'discovery', to.name);
  await click();
  await expect(error).toContainText(/no exchange was sent/i, { timeout: 30000 });
  const failed = (await error.innerText()).match(/[0-9a-f]{32}/);
  if (!failed) throw new Error('Missing operator reference');
  const localLog = path.join(fixture, from.name + '-api.log');
  const failedHop = () => events(localLog, x => x.Reference === failed[0] && x.Stage?.startsWith('discovery-'))[0];
  await expect.poll(failedHop).toBeDefined();
  expect(failedHop().ElapsedMs).toBeGreaterThanOrEqual(0);
  expect((await call(page, from, '/activity')).operations.filter(x => x.state === 'awaiting-peer')).toHaveLength(0);
  record(stage, 'passed', { replica: 1, hop: failedHop().Stage, reason: failedHop().Reason,
    elapsedMs: Math.round(failedHop().ElapsedMs) });
  if (from === nr) {
    stage = 'reverse-discovery-deadline';
    route(1, 'reverse-deadline', from.name);
    await click();
    await expect(error).toContainText(/reverse-api/i, { timeout: 30000 });
    const peerReference = (await error.innerText()).match(/peer reference ([0-9a-f]{32})/i)?.[1];
    expect(peerReference).toBeTruthy();
    const peerLog = path.join(fixture, 'rateldesk-api.log');
    const timedOut = () => events(peerLog, x => x.Reference === peerReference && x.Stage === 'reverse-api' &&
      x.OperationId === failedHop().OperationId && x.Reason === 'response-headers')[0];
    await expect.poll(timedOut).toBeDefined();
    expect(timedOut().ElapsedMs).toBeLessThan(23000);
    expect(journal().filter(x => x.event === 'reverse-headers-withheld')).toHaveLength(1);
    record(stage, 'passed', { replica: 1, hop: timedOut().Stage, reason: timedOut().Reason,
      elapsedMs: Math.round(timedOut().ElapsedMs) });
  }
  stage = from.name + '-lost-exchange';
  route(1, 'lost-response', to.name);
  await click();
  await expect(error).toContainText(/outcome is unknown/i, { timeout: 30000 });
  const pending = (await call(page, from, '/activity')).operations.filter(x => x.state === 'awaiting-peer');
  expect(pending).toHaveLength(1);
  const id = pending[0].operationId;
  const reference = id.replaceAll('-', '');
  expect(failedHop().OperationId).toBe(id);
  expect(journal().some(x => x.event === 'discovery-blocked' && x.reference === reference)).toBe(true);
  expect(journal().filter(x => x.event === 'committed-response-dropped' && x.reference === reference && x.replica === 1)).toHaveLength(1);
  record(stage, 'passed');
  stage = from.name + '-reload-and-resume';
  route(2);
  await account(page, from); // full navigation destroys the previous circuit
  const row = page.getByTestId('pairing-operation').filter({ hasText: id });
  await row.getByTestId('resume-pairing').click();
  const final = page.getByTestId(ids.final);
  await expect(final).toBeVisible({ timeout: 30000 });
  const receipt = await call(page, from, '/activity?operationId=' + id);
  expect(receipt.operations.map(x => x.state)).toEqual(['complete']);
  expect(journal().filter(x => x.event === 'exchange-returned' && x.reference === reference && x.replica === (to === nr ? 2 : 1))).toHaveLength(1);
  const backend = path.join(fixture, 'netratel-api2.log');
  await expect.poll(() => events(backend, x => x.OperationId === id).length).toBeGreaterThan(0);
  const localResume = from === nr ? backend : localLog;
  const completed = () => events(localResume, x => x.OperationId === id && x.Stage === 'local-finalization' && x.Reason === 'ok');
  await expect.poll(completed).toHaveLength(1);
  if (from === nr) expect(completed()[0].Replica).not.toBe(failedHop().Replica);
  record(stage, 'passed');
  stage = from.name + '-mapped-and-tested';
  const pairId = pending[0].pairId;
  const directory = await call(page, from, '/' + pairId + '/directory');
  const tenant = directory.netRatelTenants[0], organization = directory.ratelDeskOrganizations[0];
  await selectChoice(page, ids.nrTenant, tenant.name);
  await selectChoice(page, ids.rdOrg, organization.name);
  await final.getByRole('checkbox', { name: /^Create incidents/ }).uncheck();
  await final.getByRole('checkbox', { name: /^Run automation/ }).check();
  await final.getByLabel('Connection name', { exact: true }).fill(name);
  await page.getByRole('dialog').filter({ has: final }).getByRole('button', { name: 'Save', exact: true }).click();
  await expect(final).toHaveCount(0, { timeout: 30000 });
  const rows = await call(page, from, '');
  expect(rows).toHaveLength(1);
  const mapping = rows[0].mapping;
  expect(mapping).toMatchObject({ name, pairId, netRatelTenantId: tenant.id, ratelDeskOrganizationId: organization.id, runAutomation: true, createIncidents: false });
  for (const [client, entry] of [[page, from], [other, to]]) {
    const connections = await call(client, entry, '');
    expect(connections.map(x => x.mapping?.id)).toEqual([mapping.id]);
    const test = await call(client, entry, '/' + pairId + '/mappings/' + mapping.id + '/test', {}, 'POST');
    expect(test.success).toBe(true);
  }
  record(stage, 'passed');
  return mapping;
}
async function main() {
  const browser = await chromium.launch({ executablePath: process.env.PAIRING_CHROMIUM || undefined });
  try {
    const first = await browser.newPage(), second = await browser.newPage();
    first.setDefaultTimeout(60000);
    second.setDefaultTimeout(60000);
    route(1);
    stage = 'login';
    await login(first, nr);
    await login(second, rd);
    stage = 'replica-identity-and-discovery';
    const a = await discovery(first, nr, rd, 1), b = await discovery(first, nr, rd, 2);
    expect(a.replica).not.toBe(b.replica);
    expect(a.identityHash).toBe(b.identityHash);
    const reverseA = await discovery(second, rd, nr, 1), reverseB = await discovery(second, rd, nr, 2);
    expect(reverseA.identityHash).toBe(reverseB.identityHash);
    for (const [check, server, log] of [[reverseA, a, 'netratel-api.log'], [reverseB, b, 'netratel-api2.log']]) {
      const served = () => events(path.join(fixture, log),
        x => x.OperationId === check.operationId && x.Replica === server.replica && x.Endpoint?.endsWith('/metadata'));
      await expect.poll(() => served().length).toBeGreaterThanOrEqual(2);
    }
    record(stage, 'passed');
    const original = await recover(first, nr, second, rd, 'Cluster A');
    stage = 'offline-delete';
    route(2, 'offline', 'netratel');
    await call(second, rd, '/' + original.pairId + '/mappings/' + original.id, undefined, 'DELETE');
    expect(await call(second, rd, '')).toHaveLength(0);
    const cleanup = async () => (await call(second, rd, '/activity')).cleanups.find(x => x.mappingId === original.id);
    await expect.poll(async () => (await cleanup())?.attempts, { timeout: 45000, intervals: [1000] }).toBe(1);
    expect((await cleanup()).state).toBe('pending');
    await account(second, rd);
    await expect(second.getByTestId('pairing-cleanup')).toContainText(/peer cleanup pending/i);
    record(stage, 'passed');
    route(1);
    const replacement = await recover(second, rd, first, nr, 'Cluster B');
    expect(replacement.id).not.toBe(original.id);
    const prior = (await call(first, nr, '/activity')).operations;
    expect(prior.map(x => x.state)).toEqual(['superseded']);
    const retired = await first.context().request.post(nr.web + admin + '/operations/' + prior[0].operationId + '/resume', {
      headers: { Origin: nr.web, 'X-Requested-With': 'XMLHttpRequest', 'X-NetRatel-Account-Request': '1' }
    });
    expect(retired.status()).toBe(410);
    expect((await retired.json()).code).toBe('pairing-retry-unavailable');
    stage = 'late-cleanup';
    await expect.poll(async () => (await cleanup()).state, { timeout: 155000, intervals: [3000] }).toBe('superseded');
    const test = await call(first, nr, '/' + replacement.pairId + '/mappings/' + replacement.id + '/test', {}, 'POST');
    expect(test.success).toBe(true);
    record(stage, 'passed');
    stage = 'full-delete';
    await call(second, rd, '/' + replacement.pairId, undefined, 'DELETE');
    await expect.poll(async () => (await call(second, rd, '/activity')).cleanups.find(x => !x.mappingId)?.state,
      { timeout: 45000, intervals: [1000] }).toBe('reconciled');
    expect(await call(first, nr, '')).toHaveLength(0);
    await account(second, rd);
    await expect(second.getByTestId('pairing-cleanup').filter({ hasText: /peer cleanup confirmed/i })).toHaveCount(1);
    record(stage, 'passed');
  } finally { await browser.close(); }
}
main().catch(error => {
  record(stage, 'failed', { line: error.stack?.match(/cluster_pair.js:(\d+)/)?.[1] });
  process.exitCode = 1;
});
