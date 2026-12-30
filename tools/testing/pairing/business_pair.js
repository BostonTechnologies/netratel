// Task acceptance against actual current products. All writes use authorized owner APIs.
// Read-only SQL proves durable receipt/history; private tokens remain in proxy memory.
const fs = require('fs');
const path = require('path');
const http = require('http');
const crypto = require('crypto');
const child = require('child_process');
const { safeFailure } = require('./safe_failure');
const { admissionIdentity } = require('./admission_identity');
function requiredDirectory(name) {
  const value = process.env[name];
  if (!value || !path.isAbsolute(value)) throw new Error(name + ' must explicitly select an absolute owned fixture/source directory');
  return path.resolve(value);
}
const runtimeRoot = requiredDirectory('NETRATEL_PAIRING_RUNTIME_ROOT');
const fixture = path.join(runtimeRoot, 'actual-pair');
const statePath = path.join(fixture, 'private-state.json');
const state = JSON.parse(fs.readFileSync(statePath, 'utf8'));
const evidence = path.join(fixture, 'business-evidence');
fs.mkdirSync(evidence, { recursive: true, mode: 0o700 });
const nrSource = requiredDirectory('NETRATEL_PAIRING_SOURCE_ROOT');
const rdSource = requiredDirectory('RATELDESK_PAIRING_SOURCE_ROOT');
const docker = ['--host=unix:///var/run/docker.sock'];
const dockerEnv = { ...process.env };
for (const key of ['DOCKER_HOST', 'DOCKER_CONTEXT', 'DOCKER_TLS', 'DOCKER_TLS_VERIFY', 'DOCKER_CERT_PATH']) delete dockerEnv[key];
function dockerCall(args, options = {}) {
  return child.execFileSync('docker', docker.concat(args), { env: dockerEnv, encoding: 'utf8', timeout: 60000, maxBuffer: 2 * 1024 * 1024, ...options });
}
function requireProof(condition, message) {
  if (condition) return;
  const error = new Error(message);
  // Retain just the calling line through safeFailure. Never include the body or message.
  Error.captureStackTrace(error, requireProof);
  throw error;
}
function safeJson(file, value) { fs.writeFileSync(file, JSON.stringify(value, null, 2), { mode: 0o600 }); }
function sql(product, query) {
  // No state mutation, owner grant seeding, secret unprotection or credential printing.
  const text = dockerCall(['exec', state.container, 'psql', '-XqAt', '-v', 'ON_ERROR_STOP=1', '-U', 'postgres', '-d', state.products[product].database,
    '-c', 'BEGIN TRANSACTION READ ONLY; ' + query + '; COMMIT;']);
  return JSON.parse(text.trim().split('\n').filter(Boolean).pop() || 'null');
}
function literal(value) { return "'" + String(value).replaceAll("'", "''") + "'"; }
function counts() {
  return {
    netratel: sql('netratel', `SELECT json_build_object('flows',(SELECT count(*) FROM "FlowRuns"),'actions',(SELECT count(*) FROM "FlowActions"),'jobs',(SELECT count(*) FROM "JobRuns"))`),
    rateldesk: sql('rateldesk', `SELECT json_build_object('incidents',(SELECT count(*) FROM "Tickets" WHERE "Discriminator"='Incident'),'receipts',(SELECT count(*) FROM "IncidentCreateReceipts"),'tasks',(SELECT count(*) FROM "Tickets" WHERE "Discriminator"='RequestTask'))`),
  };
}
async function until(label, operation, seconds = 60) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    const result = await operation();
    if (result) return result;
    await new Promise(resolve => setTimeout(resolve, 500));
  }
  throw new Error(label + ' did not complete within its bounded deadline');
}
function upstream(method, route, headers, body, productName = 'rateldesk') {
  return new Promise((resolve, reject) => {
    const clean = { ...headers }; delete clean.host; delete clean.connection; delete clean['transfer-encoding'];
    clean['content-length'] = body.length;
    const request = http.request({ host: '127.0.0.1', port: state.products[productName].internalApiPort || state.products[productName].apiPort, path: route, method, headers: clean, timeout: 30000 }, response => {
      const parts = []; let length = 0;
      response.on('data', part => { length += part.length; if (length > 512 * 1024) response.destroy(new Error('Actual peer response exceeded fixture bound')); else parts.push(part); });
      response.on('error', reject);
      response.on('end', () => resolve({ status: response.statusCode, headers: response.headers, body: Buffer.concat(parts) }));
    });
    request.on('timeout', () => request.destroy(new Error('Actual peer request exceeded fixture deadline')));
    request.on('error', reject); request.end(body);
  });
}
async function runProxy(productName = 'rateldesk') {
  const listenPort = productName === 'rateldesk' ? state.products.rateldesk.proxyPort : state.products.netratel.apiPort;
  requireProof(Number.isInteger(listenPort), 'Launcher must allocate rateldesk.proxyPort before starting the fixture proxy');
  const controlToken = crypto.randomBytes(32).toString('base64url');
  safeJson(path.join(fixture, productName === 'rateldesk' ? 'proxy-private.json' : 'netratel-proxy-private.json'), { controlToken });
  let armed = false, lost = false, original = null, callback = null, alertPreview = null;
  let traceArmed = false, traceOriginal = null;
  const tracePath = process.env.PAIRING_NAMED_QUEUES === '1'
    ? '/api/v1/integrations/netratel/queued-incidents' : '/api/v1/integrations/netratel/incidents';
  let holdCallbacks = false, blockReads = false, blockedReads = 0;
  let ingestGate = null;
  const heldCallbacks = new Map();
  const admissionCounts = new Map();
  const observations = [];
  let dropSensorResponse = false;
  const server = http.createServer(async (incoming, outgoing) => {
    try {
      const chunks = []; let size = 0;
      for await (const chunk of incoming) { size += chunk.length; requireProof(size <= 256 * 1024, 'Actual fixture request exceeded bound'); chunks.push(chunk); }
      const body = Buffer.concat(chunks);
      if (incoming.url === '/__fixture/health') { outgoing.writeHead(200, { 'content-type': 'application/json' }); outgoing.end('{"ready":true}'); return; }
      if (incoming.url === '/__fixture/control') {
        requireProof(incoming.headers['x-fixture-control'] === controlToken, 'Fixture control requires its private capability');
        const command = JSON.parse(body.toString('utf8') || '{}');
        let result;
        if (command.action === 'arm') { armed = true; result = { armed: true }; }
        else if (command.action === 'arm-sensor') {
          requireProof(!armed && !dropSensorResponse, 'Arm the Sensor response independently before the disk test');
          dropSensorResponse = true; result = { armed: true };
        }
        else if (command.action === 'arm-trace') { traceArmed = true; result = { armed: true }; }
        else if (command.action === 'replay-trace') {
          requireProof(traceOriginal !== null, 'An actual committed response-loss request must exist before replay');
          const reply = await upstream(traceOriginal.method, traceOriginal.route, traceOriginal.headers, traceOriginal.body);
          requireProof(reply.status === 200, 'Identical v2 incident replay must return its original acceptance');
          result = { status: reply.status, receipt: JSON.parse(reply.body.toString('utf8')) };
        }
        else if (command.action === 'hold-terminal-callbacks') { holdCallbacks = true; result = { holding: true }; }
        else if (command.action === 'block-execution-reads') { blockReads = true; result = { blocked: true }; }
        else if (command.action === 'restore-execution-reads') { blockReads = false; result = { blocked: false, blockedReads }; }
        else if (command.action === 'callback-fault-state') result = { held: Array.from(heldCallbacks.keys()), blockedReads };
        else if (command.action === 'admission-counts') result = { admissions: Array.from(admissionCounts, ([key, count]) => ({ key, count })) };
        else if (command.action === 'hold-next-ingest') {
          requireProof(productName === 'netratel' && ingestGate === null, 'Only the owned provider proxy can hold an admission');
          ingestGate = { release: null };
          result = { armed: true };
        }
        else if (command.action === 'ingest-hold-status') result = { held: ingestGate?.release != null };
        else if (command.action === 'release-held-ingest') {
          requireProof(ingestGate?.release != null, 'An actual provider ingest must arrive before it can be released');
          ingestGate.release();
          result = { released: true };
        }
        else if (command.action === 'release-terminal-callbacks') {
          holdCallbacks = false;
          for (const held of heldCallbacks.values()) {
            const delivered = await upstream(held.method, held.route, held.headers, held.body);
            requireProof(delivered.status === 204, 'The original held authenticated callback must reconcile successfully');
          }
          result = { delivered: heldCallbacks.size }; heldCallbacks.clear();
        }
        else if (command.action === 'observations') result = { lost, observations };
        else if (command.action === 'alert-preview') {
          requireProof(original && alertPreview, 'The receiver must preview the committed typed alert');
          const context = JSON.parse(original.body.toString('utf8')).context;
          requireProof(require('node:util').isDeepStrictEqual(context, alertPreview.context),
            'The prepared alert preview and create wire requests must carry the same typed context');
          result = alertPreview.report;
        }
        else if (command.action === 'replay') {
          requireProof(original !== null && lost, 'An actual committed response-loss request must exist before replay');
          const reply = await upstream(original.method, original.route, original.headers, original.body);
          requireProof(reply.status === 200, 'Identical original incident replay must return its original committed receipt with HTTP 200');
          result = { status: reply.status, receipt: JSON.parse(reply.body.toString('utf8')) };
        } else if (command.action === 'cached-receiver-status') {
          requireProof(original !== null && lost, 'An actual committed original incident request must exist');
          const headers = { ...original.headers };
          const authorization = headers.authorization;
          requireProof(typeof authorization === 'string' && authorization.startsWith('Bearer '), 'The original actual business authorization must remain in private proxy memory');
          const token = authorization.slice('Bearer '.length);
          const parts = token.split('.');
          requireProof(parts.length === 3, 'Revocation proof requires the actual signed bearer expiry');
          const claims = JSON.parse(Buffer.from(parts[1], 'base64url').toString('utf8'));
          requireProof(Number.isSafeInteger(claims.exp) && claims.exp > 0, 'Actual signed bearer expiry is required to distinguish revocation from natural expiry');
          const reply = await upstream(original.method, original.route, headers, original.body);
          result = { status: reply.status, expiresAtUnixSeconds: claims.exp, credentialSha256: crypto.createHash('sha256').update(token).digest('hex') };
        } else if (command.action === 'callback-replay') {
          requireProof(callback !== null, 'An actual authenticated callback must have been captured');
          const reply = await upstream(callback.method, callback.route, callback.headers, callback.body);
          requireProof(reply.status === 204, 'Identical actual provider result callback replay must remain harmless'); result = { status: reply.status };
        } else throw new Error('Unknown fixture control operation');
        outgoing.writeHead(200, { 'content-type': 'application/json', 'cache-control': 'no-store' }); outgoing.end(JSON.stringify(result)); return;
      }
      if (productName === 'netratel' && incoming.method === 'POST' && incoming.url === '/internal/ingest') {
        const value = JSON.parse(body.toString('utf8'));
        const key = admissionIdentity(value);
        admissionCounts.set(key, (admissionCounts.get(key) || 0) + 1);
        if (ingestGate && !ingestGate.release) {
          await new Promise(resolve => {
            const release = () => { clearTimeout(deadline); ingestGate = null; resolve(); };
            const deadline = setTimeout(release, 15000);
            ingestGate.release = release;
          });
        }
      }
      if (productName === 'netratel' && blockReads && incoming.method === 'GET' && incoming.url.startsWith('/internal/executions/')) {
        blockedReads++; outgoing.writeHead(503, { 'content-type': 'application/json' }); outgoing.end('{"code":"owned-transport-unavailable"}'); return;
      }
      if (productName === 'rateldesk' && holdCallbacks && incoming.method === 'POST' && incoming.url === '/api/v1/orchestration/provider/callback') {
        const value = JSON.parse(body.toString('utf8'));
        if (['succeeded', 'failed', 'cancelled', 'unknown'].includes(value.status)) {
          heldCallbacks.set(value.requestTaskId + ':' + value.orchestrationRunId + ':' + value.status,
            { method: incoming.method, route: incoming.url, headers: { ...incoming.headers }, body });
          outgoing.writeHead(204); outgoing.end(); return;
        }
      }
      const reply = await upstream(incoming.method, incoming.url, incoming.headers, body, productName);
      if (armed && !lost && productName === 'rateldesk' && incoming.method === 'POST' &&
          ['/api/v1/integrations/netratel/incident-templates/preview',
            '/api/v1/integrations/netratel/authored-preview'].includes(incoming.url) && reply.status === 200) {
        const request = JSON.parse(body.toString('utf8'));
        if (request.context.alertSource) alertPreview = { context: request.context, report: JSON.parse(reply.body.toString('utf8')) };
      }
      if (productName === 'rateldesk' && traceArmed && traceOriginal === null && incoming.method === 'POST' &&
          incoming.url === tracePath && reply.status === 201) {
        const value = JSON.parse(reply.body.toString('utf8'));
        const incidentId = value.integrationReceipt.incidentId;
        const committed = sql('rateldesk', `SELECT json_build_object('receipts', (SELECT count(*) FROM "IncidentCreateReceipts" WHERE "IncidentId"=${literal(incidentId)}), 'reports', (SELECT count(*) FROM "AutomationIncidentReports" WHERE "IncidentId"=${literal(incidentId)}), 'relations', (SELECT count(*) FROM "TicketRelations" WHERE "Id"=${literal(value.integrationReceipt.originRelation.relationId)}::uuid))`);
        requireProof(committed.receipts === 1 && committed.reports === 1 && committed.relations === 1,
          'Trace response loss must follow one atomic committed incident/report/relation/receipt');
        traceOriginal = { method: incoming.method, route: incoming.url, headers: { ...incoming.headers }, body };
        outgoing.destroy(); return;
      }
      if (incoming.method === 'POST' && incoming.url === '/api/v1/orchestration/provider/callback' && reply.status === 204) {
        const value = JSON.parse(body.toString('utf8'));
        if (value.status === 'succeeded') callback = { method: incoming.method, route: incoming.url, headers: { ...incoming.headers }, body };
      }
      if (productName === 'rateldesk' && incoming.method === 'POST' &&
          ['/api/v1/incidents/', '/api/v1/integrations/netratel/incidents',
            '/api/v1/integrations/netratel/authored-incidents'].includes(incoming.url) && incoming.headers['idempotency-key']) {
        const key = incoming.headers['idempotency-key'];
        observations.push({ method: 'POST', status: reply.status, key, bodySha256: crypto.createHash('sha256').update(body).digest('hex') });
        const sensor = dropSensorResponse && incoming.url === '/api/v1/integrations/netratel/authored-incidents';
        if (((armed && !lost) || sensor) && reply.status === 201) {
          const committed = sql('rateldesk', `SELECT json_build_object('receipts', (SELECT count(*) FROM "IncidentCreateReceipts" WHERE "Key"=${literal(key)}), 'incidents', (SELECT count(*) FROM "Tickets" t JOIN "IncidentCreateReceipts" r ON r."IncidentId"=t."Id" WHERE r."Key"=${literal(key)} AND t."Discriminator"='Incident'))`);
          requireProof(committed.receipts === 1 && committed.incidents === 1, 'Receiver must independently commit exactly one receipt/incident before its success response is lost');
          if (sensor) dropSensorResponse = false;
          else {
            original = { method: incoming.method, route: incoming.url, headers: { ...incoming.headers }, body };
            lost = true;
          }
          observations.push({ committedBeforeLoss: true, key, receiptCount: committed.receipts, incidentCount: committed.incidents });
          outgoing.destroy(); return;
        }
      }
      const headers = { ...reply.headers }; delete headers['transfer-encoding']; delete headers.connection; headers['content-length'] = reply.body.length;
      outgoing.writeHead(reply.status, headers); outgoing.end(reply.body);
    } catch (error) {
      if (!outgoing.destroyed) { outgoing.writeHead(502, { 'content-type': 'application/json' }); outgoing.end('{"code":"fixture-upstream-failure"}'); }
      // No body, token, endpoint or arbitrary exception serialization is persisted.
      fs.appendFileSync(path.join(evidence, 'proxy-errors.log'), error.constructor.name + '\n', { mode: 0o600 });
    }
  });
  server.listen(listenPort, '127.0.0.1', () => console.log('Owned actual-business proxy ready'));
  const close = () => { original = null; callback = null; server.close(() => process.exit(0)); };
  process.on('SIGTERM', close); process.on('SIGINT', close);
  // Keep both loopback helpers alive through the offline restart checks.
  // The optional 50 extra polls and recovery add about 14 minutes of wall time.
  const proxyMinutes = process.env.PAIRING_SENSOR_QUEUE === '1' ? 35 : 20;
  setTimeout(close, proxyMinutes * 60 * 1000).unref();
}
async function control(action, productName = 'rateldesk') {
  const privateControl = JSON.parse(fs.readFileSync(path.join(fixture, productName === 'rateldesk' ? 'proxy-private.json' : 'netratel-proxy-private.json'), 'utf8'));
  const controlPort = productName === 'rateldesk' ? state.products.rateldesk.proxyPort : state.products.netratel.apiPort;
  const response = await fetch(`http://127.0.0.1:${controlPort}/__fixture/control`, { method: 'POST',
    headers: { 'content-type': 'application/json', 'X-Fixture-Control': privateControl.controlToken }, body: JSON.stringify({ action }), signal: AbortSignal.timeout(30000) });
  requireProof(response.ok, 'Owned actual-business fixture control failed'); return response.json();
}
async function owner(entry) {
  const { request } = require(path.join(runtimeRoot, 'browser/node_modules/@playwright/test'));
  const api = await request.newContext({ baseURL: entry.api, extraHTTPHeaders: { Origin: entry.web, 'X-Requested-With': 'XMLHttpRequest', 'X-NetRatel-Account-Request': '1' } });
  const endpoint = entry.name === 'netratel' ? '/api/v2/local-auth/login' : '/api/v1/local-auth/login';
  const response = await api.post(endpoint, { data: { email: entry.email, password: state.adminPassword, rememberMe: false } });
  requireProof(response.status() === 204, `Actual ${entry.name} owner login failed (HTTP ${response.status()})`);
  return api;
}
async function apiJson(api, route, data, method = 'GET', allowed = null) {
  const response = await api.fetch(route, { method, data, timeout: 30000 });
  if (allowed && allowed.includes(response.status())) return { status: response.status(), body: await response.json() };
  if (!response.ok()) {
    let code = 'unknown';
    try { const body = await response.json(); if (typeof body.code === 'string' && /^[a-z0-9_-]{1,80}$/.test(body.code)) code = body.code; } catch {}
    throw new Error(`Actual owner ${method} ${route} returned HTTP ${response.status()} (${code})`);
  }
  return response.status() === 204 ? null : response.json();
}
function product(name) { const entry = state.products[name]; return { ...entry, name, api: `http://127.0.0.1:${entry.apiPort}`, web: entry.publicWebOrigin || `http://127.0.0.1:${entry.webPort}` }; }
async function startClient(nrApi, tenant) {
  const output = path.join(nrSource, 'src/NetRatel/NetRatel.Client/bin/Debug/net10.0');
  requireProof(fs.existsSync(path.join(output, 'NetRatel.Client')), 'Actual current Debug Client output is required');
  const issued = await apiJson(nrApi, `/api/v1/tenants/${tenant}/enrollment-codes`, { validForMinutes: 5, maxUses: 1, note: 'Disposable actual source-pair acceptance' }, 'POST');
  requireProof(typeof issued.enrollmentCode === 'string', 'Actual enrollment response must contain its single-use code');
  const container = 'pairing-native-client-' + state.fixtureId;
  const trust = state.products.netratel.clientTrustBundle;
  requireProof(trust && fs.existsSync(trust), 'Owned TLS CA combined trust bundle is required');
  const clientConfig = path.join(fixture, 'clientsettings.json');
  safeJson(clientConfig, { Client: { ApiBaseUrl: product('netratel').api, EnrollmentCode: issued.enrollmentCode, Environment: 'Prod' },
    Gateway: { Endpoint: state.products.netratel.gatewayEndpoint, TelemetrySlowIntervalSeconds: 5 },
    RemoteSupport: { Handover: { Enabled: false } } });
  let created = false;
  try {
    dockerCall(['create', '--name', container, '--network', 'host', '--label', 'netratel.pairing.fixture=' + state.fixtureId,
      '-e', 'SSL_CERT_FILE=/run/pairing-trust.pem', '-e', 'DOTNET_ENVIRONMENT=Production', '-e', 'NetRatel_CREDENTIAL_MACHINE_ID=' + crypto.randomUUID(),
      '-w', '/client', 'mcr.microsoft.com/dotnet/runtime:10.0', '/client/NetRatel.Client', '--service']);
    created = true;
    const updated = JSON.parse(fs.readFileSync(statePath, 'utf8')); updated.clientContainer = container; safeJson(statePath, updated);
    const binary = path.join(output, 'NetRatel.Client.dll');
    const binarySha256 = crypto.createHash('sha256').update(fs.readFileSync(binary)).digest('hex');
    dockerCall(['cp', output + '/.', container + ':/client']);
    dockerCall(['cp', clientConfig, container + ':/client/clientsettings.json']);
    dockerCall(['cp', trust, container + ':/run/pairing-trust.pem']);
    dockerCall(['start', container]);
    const copiedSha256 = dockerCall(['exec', container, 'sha256sum', '/client/NetRatel.Client.dll']).trim().split(/\s+/)[0];
    requireProof(copiedSha256 === binarySha256, 'Owned native Client must execute the exact current binary copied for this acceptance');
    receipt.clientBinarySha256 = binarySha256; safeJson(path.join(evidence, 'receipt.json'), receipt);
    return container;
  } catch (error) {
    if (created) dockerCall(['rm', '-f', container]);
    throw error;
  } finally { fs.rmSync(clientConfig, { force: true }); }
}
const receipt = { fixtureId: state.fixtureId, results: [], stages: {}, historyPreserved: false, cleanupComplete: false };
let incidentContext = null;
// Failure evidence contains only this fixed source-code catalogue and typed observations.
const diagnosticCodes = new Set(`partial unsupported invalid_clock future_clock stale before_evaluation_fence before_receipt_fence reordered_clock unknown_service unproven_missing stale_watch_policy invalid_number numeric_uncertainty stream_unavailable restart stream_changed disk_collection_unavailable disk_collection_metadata_required disk_collection_clock_mismatch disk_collection_changed reordered_disk_collection
monitoring_immutable_event_invalid flow_handoff_unknown flow_event_conflict flow_capacity_pending flow_ingress_rejected flow_handoff_unverified flow_receipt_pending flow_run_pending flow_succeeded flow_skipped flow_failed flow_delivery_unknown
monitoring-admission-invalid monitoring-authority-unavailable monitoring-dispatch-unavailable monitoring-event-invalid monitoring-evidence-changed monitoring-evidence-or-occurrence-unavailable monitoring-evidence-unavailable monitoring-intent-mismatch monitoring-outbox-changed monitoring-owner-expired monitoring-owner-unavailable monitoring-published-flow-unavailable monitoring-run-mismatch monitoring-run-unavailable monitoring-target-removed monitoring-target-unavailable
execution-authority-revoked execution-budget-exhausted execution-cancelled execution-completed execution-failed flow-disabled flow-state-invalid delivery-unknown retry-waiting interrupted-delivery-unknown action-budget-exhausted action-budget-exhausted-unknown action-failed action-lease-lost action-not-reached action-outcome-not-committed action-receipt-not-committed action-state-invalid
runtime-input-invalid runtime-graph-adaptation runtime-plan runtime-failed condition-false historical-receiver-evidence-unavailable receiver-preparation-retry receiver-preparation-unavailable receiver-preparation-not-committed receiver-evidence-not-persisted receiver-final-reconciliation-required receiver-create-not-started
connector-current-authority-denied connector-current-owner-or-revision-denied connector-disabled-or-owner-denied connector-unavailable receiver-auth-rejected receiver-authentication-rejected receiver-binding-unverified receiver-capability-drift receiver-current-authority-denied receiver-current-authority-unavailable receiver-current-grant-rejected receiver-current-profile-denied receiver-current-profile-unavailable receiver-current-target-rejected receiver-endpoint-unreachable receiver-identity-mismatch receiver-paired-grant-changed receiver-rate-limited receiver-read-unavailable receiver-readiness-expired receiver-readiness-invalid receiver-readiness-required receiver-readiness-timeout receiver-readiness-unverified receiver-receipt-missing receiver-receipt-unverified receiver-target-rejected receiver-target-unverified incident-created incident-receipt-verified delivery-transport-unknown delivery-interrupted automatic-replay-horizon-exhausted`.split(/\s+/));
function diagnosticCode(value) { return value == null ? null : diagnosticCodes.has(value) ? value : 'unrecognized'; }
function diagnosticId(value) { return typeof value === 'string' && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value) ? value : null; }
function diagnosticNumber(value, maximum = Number.MAX_SAFE_INTEGER) { return Number.isSafeInteger(value) && value >= 0 && value <= maximum ? value : null; }
function diagnosticTime(value) { return typeof value === 'string' && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|[+-]\d\d:\d\d)$/.test(value) && Number.isFinite(Date.parse(value)) ? value : null; }
function diagnosticCollection(value) { return { collectionId: diagnosticId(value?.collectionId), collectedAtUtc: diagnosticTime(value?.collectedAtUtc) }; }
async function captureIncidentFailure(nrApi) {
  if (!incidentContext || !nrApi) return;
  const c = incidentContext, snapshot = { tenantId: c.tenant, agentId: diagnosticId(c.agentId), ruleId: diagnosticId(c.ruleId), flowId: diagnosticId(c.flowId), flowVersionId: diagnosticId(c.flowVersionId), ruleWriteAccepted: c.ruleWriteAccepted };
  async function observe(name, operation) {
    try { snapshot[name] = await operation(); }
    catch (error) { snapshot[name] = { exceptionType: ['Error', 'TypeError', 'SyntaxError', 'TimeoutError'].includes(error.constructor.name) ? error.constructor.name : 'Error' }; }
  }
  await observe('monitoring', async () => {
    const rows = await apiJson(nrApi, `/api/v2/tenants/${c.tenant}/monitoring/agents/${c.agentId}/series`);
    return rows.filter(r => r.series.ruleId === c.ruleId && r.series.agentId === c.agentId).slice(0, 4).map(r => ({
      phase: diagnosticNumber(r.phase, 7), evidenceQuality: diagnosticNumber(r.evidenceQuality, 1), stateRevision: diagnosticNumber(r.stateRevision), suppressed: r.suppressed === true,
      cursor: { connectionEpoch: diagnosticNumber(r.cursor?.connectionEpoch), sequence: diagnosticNumber(r.cursor?.sequence) },
      evidence: { quality: diagnosticNumber(r.latestEvidence?.quality, 1), classification: diagnosticNumber(r.latestEvidence?.classification, 3), unknownReason: diagnosticCode(r.latestEvidence?.unknownReason), observedAtUtc: diagnosticTime(r.latestEvidence?.observedAtUtc), receivedAtUtc: diagnosticTime(r.latestEvidence?.receivedAtUtc) },
      lastDiskCollection: diagnosticCollection(r.lastDiskCollection), observedFence: diagnosticTime(r.notBeforeObservedAtUtc), receivedFence: diagnosticTime(r.notBeforeReceivedAtUtc), windowStartedAtUtc: diagnosticTime(r.windowStartedAtUtc), windowStartedObservedAtUtc: diagnosticTime(r.windowStartedObservedAtUtc),
      occurrence: { id: diagnosticId(r.occurrence?.occurrenceId), eventId: diagnosticId(r.occurrence?.raisedEventId), flowDispatchDisposition: diagnosticNumber(r.occurrence?.flowDispatchDisposition, 6), flowRunId: diagnosticId(r.occurrence?.flowOutcome?.flowRunId), outcome: diagnosticNumber(r.occurrence?.flowOutcome?.outcome, 3), code: diagnosticCode(r.occurrence?.flowOutcome?.code) },
    }));
  });
  await observe('sample', async () => {
    const rows = await apiJson(nrApi, '/api/v2/agent-telemetry'), row = rows.find(r => r.tenantId === c.tenant && r.agentId === c.agentId);
    return { present: !!row, authoritative: row?.isAuthoritative === true, observedAtUtc: diagnosticTime(row?.observedAtUtc), receivedAtUtc: diagnosticTime(row?.receivedAtUtc), disks: (row?.disks || []).filter(d => d.scope === c.diskScope).slice(0, 4).map(d => ({ ...diagnosticCollection(d), quality: diagnosticNumber(d.collectionQuality, 4) })) };
  });
  await observe('outbox', async () => sql('netratel', `SELECT COALESCE(json_agg(json_build_object('id',o."OutboxId",'occurrenceId',o."OccurrenceId",'status',o."Status",'attempts',o."Attempts",'code',o."Code",'flowRunId',o."FlowRunId",'nextAttemptAtUtc',o."NextAttemptAtUtc",'handedOffAtUtc',o."HandedOffAtUtc")), '[]'::json) FROM (SELECT * FROM "MonitoringFlowOutbox" WHERE "TenantId"=${c.tenant} AND "OccurrenceId" IN (SELECT "OccurrenceId" FROM "MonitoringOccurrences" WHERE "TenantId"=${c.tenant} AND "RuleId"=${literal(c.ruleId)}::uuid AND "AgentId"=${literal(c.agentId)}::uuid) ORDER BY "CreatedAtUtc" LIMIT 4) o`).map(r => ({ id: diagnosticId(r.id), occurrenceId: diagnosticId(r.occurrenceId), status: diagnosticNumber(r.status, 6), attempts: diagnosticNumber(r.attempts), code: diagnosticCode(r.code), flowRunId: diagnosticId(r.flowRunId), nextAttemptAtUtc: diagnosticTime(r.nextAttemptAtUtc), handedOffAtUtc: diagnosticTime(r.handedOffAtUtc) })));
  await observe('flowRuns', async () => sql('netratel', `SELECT COALESCE(json_agg(json_build_object('id',r."Id",'eventId',r."EventId",'occurrenceId',r."OccurrenceId",'status',r."Status",'attempts',r."Attempts",'code',r."Code",'createdAtUtc',r."CreatedAtUtc",'completedAtUtc',r."CompletedAtUtc")), '[]'::json) FROM (SELECT * FROM "FlowRuns" WHERE "TenantId"=${c.tenant} AND "FlowId"=${literal(c.flowId)}::uuid ORDER BY "CreatedAtUtc" LIMIT 4) r`).map(r => ({ id: diagnosticId(r.id), eventId: diagnosticId(r.eventId), occurrenceId: diagnosticId(r.occurrenceId), status: diagnosticNumber(r.status, 7), attempts: diagnosticNumber(r.attempts), code: diagnosticCode(r.code), createdAtUtc: diagnosticTime(r.createdAtUtc), completedAtUtc: diagnosticTime(r.completedAtUtc) })));
  await observe('flowActions', async () => sql('netratel', `SELECT COALESCE(json_agg(json_build_object('runId',a."RunId",'nodeId',a."NodeId",'status',a."Status",'attempts',a."Attempts",'code',a."Code",'receiptPresent',a."ReceiptJson" IS NOT NULL)), '[]'::json) FROM (SELECT a.* FROM "FlowActions" a JOIN "FlowRuns" r ON r."Id"=a."RunId" WHERE r."TenantId"=${c.tenant} AND r."FlowId"=${literal(c.flowId)}::uuid ORDER BY r."CreatedAtUtc",a."NodeId" LIMIT 4) a`).map(r => ({ runId: diagnosticId(r.runId), nodeId: diagnosticId(r.nodeId), status: diagnosticNumber(r.status, 6), attempts: diagnosticNumber(r.attempts), code: diagnosticCode(r.code), receiptPresent: r.receiptPresent === true })));
  await observe('committedCounts', async () => counts());
  await observe('receiverProxy', async () => {
    const value = await control('observations');
    return { lost: value.lost === true, observedCount: diagnosticNumber(value.observations.length), observations: value.observations.slice(0, 8).map(r => ({ status: diagnosticNumber(r.status, 599), committedBeforeLoss: r.committedBeforeLoss === true, receiptCount: diagnosticNumber(r.receiptCount), incidentCount: diagnosticNumber(r.incidentCount), keySha256: typeof r.key === 'string' ? crypto.createHash('sha256').update(r.key).digest('hex') : null, bodySha256: typeof r.bodySha256 === 'string' && /^[a-f0-9]{64}$/.test(r.bodySha256) ? r.bodySha256 : null })) };
  });
  receipt.incidentFailure = snapshot;
}
function record(stage, details = {}) {
  receipt.results.push({ stage, status: 'passed', ...details }); receipt.stages[stage] = 'passed';
  safeJson(path.join(evidence, 'receipt.json'), receipt); console.log(stage + ': passed');
}
async function publishReport(nrApi, tenant, kind) {
  const base = `/api/v2/tenants/${tenant}/incident-reports`;
  const { starter } = await apiJson(nrApi, base + '/fields/' + kind);
  const before = counts();
  const draft = await apiJson(nrApi, base, {
    name: 'Paired ' + kind + ' evidence', expectedVersion: 0,
    definition: { ...starter, subject: 'Paired report · ' + starter.subject }
  }, 'POST');
  const reopened = await apiJson(nrApi, base + '/' + draft.summary.id);
  const rendered = await apiJson(nrApi, base + '/preview', { definition: reopened.definition }, 'POST');
  requireProof(rendered.subject.startsWith('Paired report · ') && rendered.staffHtml.includes(kind === 'sensor' ? 'Probe evidence' : 'Monitoring evidence'),
    'The persisted draft and its source-specific preview must agree');
  const published = await apiJson(nrApi, base + '/' + draft.summary.id + '/publish',
    { expectedVersion: reopened.summary.version }, 'POST');
  const pin = published.summary.published;
  requireProof(pin.mode === 'netratel' && pin.revision === '1' && pin.templateId === kind + ':' + draft.summary.id,
    'An immutable tenant report revision must be selected');
  requireProof(JSON.stringify(before) === JSON.stringify(counts()), 'Report preview and publication must have no ticket or execution effects');
  return pin;
}
async function actualIncident(nrApi, rdApi, mapping, sample) {
  const tenant = Number(mapping.mapping.netRatelTenantId);
  const flowBase = `/api/v1/tenants/${tenant}/flows`;
  const typed = process.env.PAIRING_AUTOMATION_TRACEABILITY === '1';
  const authored = process.env.PAIRING_AUTHORED_REPORTS === '1';
  if (typed || authored)
    await apiJson(rdApi, `/api/v1/admin/system-connections/${mapping.pairId}/mappings/${mapping.mapping.id}`,
      { ...mapping.mapping, useIncidentTemplates: true, ...(authored ? { useAuthoredReports: true } : {}) }, 'PUT');
  const connector = await until('Usable current Flow connector', async () =>
    (await apiJson(nrApi, flowBase + '/connectors')).find(c => c.id.toLowerCase() === mapping.mapping.id.toLowerCase() && c.canExecute));
  requireProof(connector?.canExecute, 'Final pairing Save must provision its usable tenant-owned Flow connector automatically');
  let presentation;
  if (authored) presentation = await publishReport(nrApi, tenant, 'monitoring');
  else if (typed) {
    const catalogue = await apiJson(nrApi, `/api/v2/tenants/${tenant}/connectors/rateldesk/${connector.id}/incident-templates`);
    presentation = catalogue.templates.find(item => item.id === 'system-monitoring-report' && item.presentation.revision === '2')?.presentation;
    requireProof(presentation, 'The approved mapping must expose the actionable monitoring report revision');
  }
  const graph = await apiJson(nrApi, flowBase + '/template');
  for (const node of graph.nodes) if (node.kind === 4) {
    node.connectorId = connector.id;
    node.connectorRevision = connector.revision;
    if (presentation) node.incidentPresentation = presentation;
  }
  const validation = await apiJson(nrApi, flowBase + '/validate', graph, 'POST'); requireProof(validation.valid, 'Actual owner Flow graph must validate');
  const before = counts();
  const tested = await apiJson(nrApi, `/api/v1/admin/system-connections/${mapping.pairId}/mappings/${mapping.mapping.id}/test`, null, 'POST');
  requireProof(tested.success, 'Actual authenticated named mapping test must succeed');
  const dryRun = await apiJson(nrApi, flowBase + '/dry-run', { graph, input: { agentId: sample.agentId, ruleId: crypto.randomUUID(), ruleName: 'Actual disk acceptance', clientName: 'Actual production Client', resource: sample.disk.scope, metric: 'DiskFreeSpace', severity: 'Warning', numericValue: sample.disk.freeBytes, serviceState: null, observedAtUtc: sample.observedAtUtc } }, 'POST');
  requireProof(dryRun.valid && !dryRun.skipped && dryRun.incident, 'Actual dry-run must render the intended incident without effects');
  requireProof(JSON.stringify(counts()) === JSON.stringify(before), 'Optional Test and Flow validation/dry-run must not create an incident, task, Flow action or job');
  record('sideEffectFreeTest');
  // Retain the schema-one dry run above. With both v4 pins selected, the two
  // real sources below must take opposite paths in one published schema-two Flow.
  let sensorPin, sensorQueue, diskQueue, flow, publishedGraph = graph;
  if (authored) {
    sensorPin = await publishReport(nrApi, tenant, 'sensor');
    if (process.env.PAIRING_SENSOR_QUEUE === '1') {
      const groups = [];
      for (const name of ['Synthetic Sensor Desk', 'Synthetic Disk Desk']) {
        groups.push(await apiJson(rdApi, '/api/v1/support/groups/', {
          name, owningOrganizationId: mapping.mapping.ratelDeskOrganizationId,
          isEnabled: true, notifyMembersOnAssignment: false
        }, 'POST'));
      }
      const approvals = `/api/v1/admin/system-connections/${mapping.pairId}/mappings/${connector.id}/incident-queues`;
      const directory = `${flowBase}/connectors/${connector.id}/support-groups?revision=${connector.revision}`;
      const snapshot = await apiJson(rdApi, approvals);
      const initial = await apiJson(nrApi, directory);
      requireProof(groups.every(group => snapshot.candidates.some(c => c.id === group.id) &&
        !initial.groups.some(c => c.id === group.id)), 'Neither new queue can receive incidents before approval');
      await apiJson(rdApi, approvals, { expectedRevision: snapshot.revision, supportGroupIds: groups.map(g => g.id) }, 'PUT');
      const refreshed = await apiJson(nrApi, directory);
      [sensorQueue, diskQueue] = groups.map(group =>
        refreshed.groups.find(c => c.id === group.id && c.name === group.name));
      requireProof(sensorQueue && diskQueue && sensorQueue.id !== diskQueue.id,
        'One unchanged connector must discover two distinct approved queues');
    }
    flow = await apiJson(nrApi, flowBase + '/from-template',
      { name: 'Actual source-pair unified incident', templateId: 'unified-alert-incident' }, 'POST');
    publishedGraph = flow.draft;
    const actions = publishedGraph.nodes.filter(node => node.kind === 4);
    requireProof(actions.length === 2 && actions.some(node => node.name === 'Create sensor incident') &&
      actions.some(node => node.name === 'Create infrastructure incident'), 'Expected distinct sensor and infrastructure actions');
    for (const action of actions) {
      action.connectorId = connector.id;
      action.connectorRevision = connector.revision;
      if (sensorQueue) action.supportGroup = action.name === 'Create sensor incident' ? sensorQueue : diskQueue;
      action.incidentPresentation = action.name === 'Create sensor incident' ? sensorPin : presentation;
    }
    requireProof((await apiJson(nrApi, flowBase + '/validate', publishedGraph, 'POST')).valid,
      'The two independently pinned branches must validate together');
  } else {
    flow = await apiJson(nrApi, flowBase, { name: 'Actual source-pair disk incident' }, 'POST');
  }
  flow = await apiJson(nrApi, flowBase + '/' + flow.id + '/draft', { expectedRevision: flow.revision, name: flow.name, graph: publishedGraph }, 'PUT');
  const version = await apiJson(nrApi, flowBase + '/' + flow.id + '/publish', { expectedRevision: flow.revision }, 'POST');
  flow = await apiJson(nrApi, flowBase + '/' + flow.id);
  if (!flow.enabled) flow = await apiJson(nrApi, flowBase + '/' + flow.id + '/enabled', { expectedRevision: flow.revision, enabled: true }, 'PUT');
  requireProof(JSON.stringify(counts()) === JSON.stringify(before), 'Publication must have no delivery effects');
  const exerciseSensor = () => require('./sensor_pair')({ nrApi, rdApi, tenant, flowBase, flow, version, sensorPin,
    sensorQueue, control, apiJson, until, sql, literal, record, requireProof, counts, mapping: mapping.mapping });
  // The deletion test needs the original disk request to remain current through
  // the peer restarts. Finish the long real-time polling interval before that request.
  const prior = sensorQueue ? await exerciseSensor() : { incidents: new Set(), runs: new Set() };
  const beforeDisk = sensorQueue ? counts() : before;
  await control('arm');
  const monitoring = `/api/v2/tenants/${tenant}/monitoring`;
  const current = await apiJson(nrApi, monitoring + '/configuration');
  const ruleId = crypto.randomUUID();
  // Controlled owner rule on a genuine complete current sample. No fabricated telemetry.
  const breach = Number(sample.disk.totalBytes) + 1024, recovery = breach + 1024;
  const targets = { mode: 1, agentIds: [sample.agentId], groupIds: [] };
  const condition = { kind: 2, unit: 1, breachThreshold: breach, recoveryThreshold: recovery, resourceName: sample.disk.scope, servicePlatform: null, expectedServiceStates: [] };
  const preview = await apiJson(nrApi, monitoring + '/targets/preview', { targets, condition }, 'POST');
  requireProof(preview.agentIds.includes(sample.agentId), 'Current owner must be allowed to monitor the genuinely enrolled disk');
  incidentContext = { tenant, agentId: sample.agentId, diskScope: sample.disk.scope, ruleId, flowId: flow.id, flowVersionId: version.id, ruleWriteAccepted: false };
  await apiJson(nrApi, monitoring + '/rules/' + ruleId, { expectedConfigurationRevision: current.revision, reason: 'Controlled current disk threshold for disposable pairing acceptance', rule: {
    tenantId: tenant, ruleId, revision: 1, evaluationRevision: 1, name: 'Actual source-pair disk threshold', enabled: true, severity: 1,
    targets, condition, breachHold: '00:00:01', recoveryHold: '00:00:01', freshnessBudget: '00:01:05', publishedFlowVersionId: version.id,
  } }, 'PUT');
  incidentContext.ruleWriteAccepted = true;
  const original = await until('Actual monitored Flow committed incident receipt', async () => {
    const receipts = sql('rateldesk', `SELECT COALESCE(json_agg(json_build_object('id',"Id",'key',"Key",'fingerprint',"Fingerprint",'incidentId',"IncidentId",'namespaceId',"SourceNamespaceId",'accepted',"AcceptedJson")), '[]'::json) FROM "IncidentCreateReceipts" WHERE "SourceNamespaceId"=${literal(mapping.mapping.id)}::uuid`);
    const rows = receipts.filter(row => !prior.incidents.has(row.incidentId));
    requireProof(rows.length <= 1, 'One controlled occurrence must never create duplicate receiver receipts'); return rows.length === 1 ? rows[0] : null;
  });
  const run = await until('Actual sender original receipt recovery after lost success', async () => {
    const allRuns = await apiJson(nrApi, flowBase + '/' + flow.id + '/runs');
    const rows = allRuns.filter(row => !prior.runs.has(row.id));
    requireProof(rows.length <= 1, 'One controlled monitoring occurrence must produce one Flow run');
    if (rows[0]?.status !== 4) return null;
    const detail = await apiJson(nrApi, flowBase + '/' + flow.id + '/runs/' + rows[0].id);
    requireProof(detail.actions.length === 1 && detail.actions[0].status === 4, 'Actual Flow action must durably succeed with its original committed receiver receipt');
    requireProof(detail.actions[0].receipt.incidentId === original.incidentId, 'Actual sender must record the original receiver incident identity'); return detail;
  }, 120);
  const accepted = JSON.parse(original.accepted).integrationReceipt;
  requireProof(accepted?.key === original.key && accepted.fingerprint === original.fingerprint && accepted.sourceNamespaceId === mapping.mapping.id && accepted.incidentId === original.incidentId,
    'The durable original accepted response must preserve its exact mapping namespace, action key, fingerprint and incident identity');
  if (authored) {
    // A monitoring occurrence has no RatelDesk service request. The typed alert
    // source and staff links must point to the original NetRatel run and client.
    requireProof(accepted.contractVersion === 'rateldesk.incident-create.v4' &&
      (accepted.assignedSupportGroupId ?? null) === (diskQueue?.id ?? null) &&
      accepted.originRelation?.status === 'not-applicable' && !accepted.originRelation.relationId &&
      !accepted.originRelation.sourceRequestId && accepted.flowRunId === run.run.id,
      'The disk incident must retain the v4 contract and selected queue without inventing a service request');
    const relation = sql('rateldesk', `SELECT json_build_object('count',count(*)) FROM "AutomationIncidentReports" p
      JOIN "Tickets" t ON t."Id"=p."IncidentId" WHERE p."IncidentId"=${literal(original.incidentId)}
      AND p."FlowRunId"=${literal(accepted.flowRunId)} AND p."ActionId"=${literal(accepted.actionId)}
      AND p."SourceRequestId" IS NULL AND t."AssignedSupportGroupId" IS NOT DISTINCT FROM ${diskQueue ? literal(diskQueue.id) : 'NULL'}`);
    requireProof(relation.count === 1, 'Exactly one report must retain the accepted run, action and intended queue');
  }
  const observations = await control('observations');
  requireProof(observations.lost && observations.observations.filter(r => r.committedBeforeLoss && r.key === original.key).length === 1,
    'This exact original action HTTP 201 must be dropped only after independent durable receipt and incident commit');
  const replayed = await control('replay');
  requireProof(replayed.receipt.integrationReceipt?.incidentId === original.incidentId && JSON.stringify(replayed.receipt) === JSON.stringify(JSON.parse(original.accepted)),
    'Identical original business action must return the exact originally committed accepted response and receipt');
  if (presentation) await verifyTicketPresentation(rdApi, mapping, run.run.id, original.incidentId, presentation);
  const after = counts(); requireProof(after.rateldesk.incidents === beforeDisk.rateldesk.incidents + 1 && after.rateldesk.receipts === beforeDisk.rateldesk.receipts + 1, 'Identical replay must remain exactly one incident and one receipt');
  receipt.incidentCount = 1; receipt.receiptCount = 1; receipt.incidentId = original.incidentId; receipt.receiptId = original.id; receipt.flowRunId = run.run.id;
  record('incidentReceiptReplay', { selectedGroup: diskQueue?.name, incidentId: original.incidentId, receiptId: original.id, key: original.key, fingerprint: original.fingerprint, mappingId: mapping.mapping.id, committedBeforeLoss: true });
  if (authored && !sensorQueue) await exerciseSensor();
}

async function verifyTicketPresentation(rdApi, mapping, runId, incidentId, presentation) {
  const same = require('node:util').isDeepStrictEqual;
  const preview = await control('alert-preview');
  const prepared = sql('netratel', `SELECT "PreparedJson"->'presentationPayload' FROM "FlowActions" WHERE "RunId"=${literal(runId)}::uuid`);
  const stored = sql('rateldesk', `SELECT json_build_object('title', t."Title", 'description', t."Description",
    'html', t."OriginalEmailHtml", 'text', t."OriginalEmailText", 'organization', t."OrganizationId",
    'context', p."ContextJson"::json, 'presentation', p."PresentationJson"::json)
    FROM "Tickets" t JOIN "AutomationIncidentReports" p ON p."IncidentId"=t."Id" WHERE t."Id"=${literal(incidentId)}`);
  requireProof(same(prepared.context, stored.context) && same(presentation, stored.presentation) && same(prepared.presentation, stored.presentation),
    'Frozen sender payload and receiver retention must agree on typed alert context and immutable reference');
  requireProof(stored.context.monitoring.state === 'Firing' && stored.context.monitoring.disk.totalBytes > 0 &&
    stored.context.alertSource.occurrenceId && stored.context.links.length === 3,
    'The captured alert must retain disk measurements, occurrence and all three approved links');
  requireProof(stored.organization === mapping.mapping.ratelDeskOrganizationId &&
    stored.title === preview.subject && stored.description === preview.summary &&
    stored.text === preview.summary && stored.html === preview.primaryHtml,
    'The selected preview and committed ticket title, description and primary message must agree');
  if (presentation.mode === 'netratel') {
    const source = stored.context.alertSource;
    requireProof(source.occurrenceId === sql('netratel', `SELECT to_json("OccurrenceId") FROM "FlowRuns" WHERE "Id"=${literal(runId)}::uuid`) &&
      stored.context.links.some(link => link.kind === 'monitoring-occurrence' && link.url.includes(source.occurrenceId)) &&
      stored.context.links.some(link => link.kind === 'monitoring-client' && link.url.includes(source.clientId)) &&
      stored.context.links.some(link => link.kind === 'flow-run' && link.url.includes(runId)),
      'Alert source links must match the persisted occurrence, client and Flow run');
    const report = sql('netratel', `SELECT "PreparedJson"->'authoredReport' FROM "FlowActions" WHERE "RunId"=${literal(runId)}::uuid`);
    requireProof(stored.title.startsWith('Paired report · Actual source-pair disk threshold') &&
      stored.title === report.subject && stored.text === report.primaryText &&
      stored.text.includes('Free space') && stored.text.includes('Capacity') &&
      preview.html.includes('Monitoring evidence') && preview.plainText.startsWith(report.staffText) &&
      !stored.html.includes('Monitoring evidence'), 'Native subject, disk facts and separated staff evidence must survive delivery');
  } else {
    requireProof(stored.title.includes('Disk') && stored.description.includes('Breach threshold') &&
      stored.description.includes('Disk capacity'), 'The pinned RatelDesk report must preserve disk and threshold details');
  }
  const peek = await apiJson(rdApi, `/api/v1/incidents/${incidentId}/peek`);
  const staff = await apiJson(rdApi, `/api/v1/tickets/${incidentId}/automation-reports`);
  requireProof(peek.subject === stored.title && peek.text === stored.text && staff.length === 1 && staff[0].html === preview.html &&
    preview.staffLinks.every(link => staff[0].html.includes(link.label) && !peek.html.includes(link.url)),
    'Authorized staff source links must remain in the staff report and outside the primary ticket message');
  record('ticketPresentation', { runId, incidentId, mode: presentation.mode, templateRevision: presentation.revision, staffLinks: preview.staffLinks.length });
}
async function actualAutomation(nrApi, rdApi, connection, sample, mode = 'legacy') {
  const mapping = connection.mapping, name = 'Actual source-pair native command ' + mode;
  const marker = 'pairing-native-result-' + state.fixtureId;
  const command = "remaining=45; while [ \"$remaining\" -gt 0 ]; do if test -f /client/acceptance-command-release; then printf '%s\\n' " + marker + "; exit 0; fi; remaining=$((remaining-1)); sleep 1; done; exit 70";
  const query = '?organizationId=' + encodeURIComponent(mapping.ratelDeskOrganizationId) + '&connectionId=' + encodeURIComponent(mapping.id);
  let job;
  if (mode === 'legacy') {
    job = await apiJson(nrApi, '/api/v1/jobs/', { name, folderPath: '/', description: 'Bounded genuine production Client command', tenantId: Number(mapping.netRatelTenantId), clientIdentity: '', agentId: sample.agentId, expectedRuntimeSeconds: 30, graceSeconds: 10, hardTimeoutSeconds: 60 }, 'POST');
    await apiJson(nrApi, `/api/v1/jobs/${job.id}/steps`, { ordinal: 1, type: 0, runner: 'bash', command, scriptId: null, payloadJson: null, enabled: true }, 'POST');
  } else {
    let target = { version: 1, source: 2, agentIds: [sample.agentId] };
    if (mode === 'ha') {
      const createdGroup = await apiJson(nrApi, `/api/v2/tenants/${mapping.netRatelTenantId}/execution-groups/`,
        { name: 'Paired synthetic HA workers', description: 'Owned source-pair fixture', enabled: true, archived: false, agentIds: [sample.agentId] }, 'POST');
      target = { version: 1, source: 1, executionGroupId: createdGroup.group.id };
    }
    const choices = await apiJson(rdApi, '/api/v1/admin/orchestration/catalog/target-choices' + query);
    requireProof(choices.some(choice => choice.id === (mode === 'ha' ? target.executionGroupId : sample.agentId)), 'Paired authoring must discover the real tenant target');
    const created = await apiJson(rdApi, '/api/v1/admin/orchestration/catalog/request-definitions' + query,
      { name, folderPath: '/', tenantId: Number(mapping.netRatelTenantId), target, runner: 'bash', command,
        executionPolicy: { threadCount: 2, nodeFailurePolicy: 1 }, inputs: [] }, 'POST');
    job = { id: created.orchestrationJobDefinitionId, name: created.requestDefinitionName };
    requireProof(created.clientIdentity === '' && created.target?.kind === (mode === 'ha' ? 'executionGroup' : 'explicitNodes'), 'Canonical modern catalogue must have typed targeting and no fabricated legacy identity');
    const independent = await apiJson(nrApi, `/api/v1/jobs/${job.id}/details`);
    requireProof(independent.job && String(independent.job.id) === String(job.id) && Array.isArray(independent.steps) && independent.steps.length === 1, 'Paired creation must produce an ordinary executable NetRatel job');
    const catalogue = await apiJson(rdApi, '/api/v1/admin/orchestration/catalog/request-definitions' + query);
    requireProof(catalogue.some(item => item.requestDefinitionId === String(job.id)), 'The same existing saved connection must discover the newly authored job');
  }
  const ownedClient = JSON.parse(fs.readFileSync(statePath, 'utf8')).clientContainer;
  requireProof(ownedClient === 'pairing-native-client-' + state.fixtureId, 'Command gate belongs to the owned native fixture');
  dockerCall(['exec', ownedClient, 'rm', '-f', '/client/acceptance-command-release']);
  const templateId = crypto.randomUUID();
  const service = await apiJson(rdApi, '/api/v1/services/', { name, description: 'Disposable scoped actual automation', allowedCustomerIds: mapping.ratelDeskCustomerId ? [mapping.ratelDeskCustomerId] : [], allowedOrganizationIds: [mapping.ratelDeskOrganizationId] }, 'POST');
  const schema = JSON.stringify({ fields: [], tasks: [{ id: templateId, name, order: 1, type: 'automation', autoStart: true, dependsOn: [], expectedRuntimeMinutes: 1, graceRuntimeMinutes: 1 }] });
  const form = await apiJson(rdApi, '/api/v1/request-forms/', { serviceId: service.id, title: name, description: 'Disposable actual form task callback', organizationId: mapping.ratelDeskOrganizationId, allowedOrganizationIds: [mapping.ratelDeskOrganizationId], releaseStatus: 0, jsonSchema: schema }, 'POST');
  const binding = await apiJson(rdApi, '/api/v1/admin/orchestration/bindings', { systemConnectionId: mapping.id, requestFormId: form.id, taskTemplateId: templateId, orchestrationRequestDefinitionId: String(job.id), orchestrationRequestDefinitionName: name, orchestrationJobDefinitionId: String(job.id), orchestrationJobDefinitionName: name }, 'POST');
  requireProof(binding.enabled && binding.systemConnectionId === mapping.id, 'Actual automation binding must target the selected named mapping');
  const customers = await apiJson(rdApi, '/api/v1/customers');
  const customer = customers.find(c => c.organizationId === mapping.ratelDeskOrganizationId && c.isEnabled !== false);
  requireProof(customer, 'Actual task request requires an existing authorized customer');
  const parent = await apiJson(rdApi, '/api/v1/requests/', { title: name, description: 'Actual source-pair native execution result', priority: 0, organizationId: mapping.ratelDeskOrganizationId, customerId: customer.id, serviceId: service.id, requestFormId: form.id, payloadJson: '{}' }, 'POST');
  const tasks = await apiJson(rdApi, '/api/v1/request-tasks/?requestId=' + encodeURIComponent(parent.id));
  requireProof(tasks.items?.length === 1, 'Actual HTTP form creation must generate one automation task');
  const taskId = tasks.items[0].id;
  const acknowledged = await until('Actual recorded task acknowledgement before command release', async () => {
    const current = await apiJson(rdApi, '/api/v1/request-tasks/' + taskId);
    requireProof(current.status !== 4, 'Actual task must acknowledge its native execution');
    if (current.status !== 2 || !current.orchestratorExecutionId || !current.orchestrationExternalRequestId) return null;
    const run = await apiJson(nrApi, '/api/v1/jobruns/' + current.orchestratorExecutionId);
    return run.status === 1 ? current : null;
  }, 30);
  const bindingProof = sql('netratel', `SELECT COALESCE(json_agg(json_build_object('tenantId',"TenantId",'agentId',"AgentId",'targetPlanDigest',"TargetPlanDigest",'executionId',"ExecutionId",'mappingId',"LinkId",'taskId',"RequestTaskId",'parentId',"ParentRequestId",'externalRequestId',"RequestId")), '[]'::json) FROM "ManagedOrchestrationRequestBindings" WHERE "RequestTaskId"=${literal(taskId)} AND "ParentRequestId"=${literal(parent.id)}`);
  requireProof(bindingProof.length === 1 && (mode === 'legacy' ? bindingProof[0].agentId === sample.agentId : bindingProof[0].agentId === null && typeof bindingProof[0].targetPlanDigest === 'string') && bindingProof[0].mappingId === mapping.id && bindingProof[0].executionId === acknowledged.orchestratorExecutionId && bindingProof[0].tenantId === Number(mapping.netRatelTenantId) && String(bindingProof[0].externalRequestId) === acknowledged.orchestrationExternalRequestId,
    'Actual acknowledged execution must preserve one server-owned selected mapping/task/agent binding');
  const nativeContainer = JSON.parse(fs.readFileSync(statePath, 'utf8')).clientContainer;
  requireProof(nativeContainer === 'pairing-native-client-' + state.fixtureId, 'Command release must belong to the owned native Client');
  dockerCall(['exec', nativeContainer, 'touch', '/client/acceptance-command-release']);
  const completed = await until('Actual recorded native execution and provider result', async () => {
    const current = await apiJson(rdApi, '/api/v1/request-tasks/' + taskId);
    requireProof(current.status !== 4 && current.lastAutomationStatus !== 'failed', 'Actual automation task failed rather than returning its native result');
    return current.status === 3 && current.lastAutomationStatus === 'succeeded' ? current : null;
  }, 120);
  const executionId = completed.orchestratorExecutionId;
  requireProof(executionId && completed.completedAt && completed.orchestrationExternalRequestId, 'Actual acknowledged task must preserve correlated execution and completion identity');
  const run = await apiJson(nrApi, '/api/v1/jobruns/' + executionId);
  requireProof(run.status === 2 && String(run.jobId) === String(job.id) && (mode === 'legacy' ? run.agentId === sample.agentId : run.isAggregate && run.agentId === null && run.targetCount === 1), 'Actual current production Client job must succeed on the selected authorized agent');
  const activities = sql('netratel', `SELECT COALESCE(json_agg(json_build_object('agentId',"AgentId",'result',"ResultJson")), '[]'::json) FROM "JobTaskActivities" WHERE "JobRunId"=${literal(executionId)}::bigint OR "JobRunId" IN (SELECT "NativeRunId" FROM "JobRunNodes" WHERE "ParentRunId"=${literal(executionId)}::bigint)` );
  requireProof(activities.length === 1, 'Actual execution must record exactly one native task activity');
  const output = JSON.parse(activities[0].result);
  requireProof(output.exitCode === 0 && Array.isArray(output.stdout) && output.stdout.includes(marker), 'Actual native command result must include the unique marker and successful exit code');
  const result = JSON.parse(completed.resultJson);
  requireProof(result.status === 'succeeded' && String(result.orchestrationRunId) === String(executionId) && String(result.resultJson).includes(marker), 'Actual authenticated provider callback must carry the correlated execution result');
  const before = await apiJson(rdApi, `/api/v1/requests/${parent.id}/worklogs`);
  const successWorklogs = before.filter(r => String(r.notesText).includes("reported 'succeeded'"));
  requireProof(successWorklogs.length === 1 && successWorklogs[0].technicianId === null && String(successWorklogs[0].notesText).includes(executionId),
    'Actual machine callback must create exactly one correlated success worklog without impersonating a human technician');
  await control('callback-replay');
  const after = await apiJson(rdApi, `/api/v1/requests/${parent.id}/worklogs`);
  requireProof(JSON.stringify(before.map(r => r.id).sort()) === JSON.stringify(after.map(r => r.id).sort()), 'Actual terminal callback replay must not duplicate task worklogs');
  receipt.executionId = String(executionId); receipt.resultReceived = true; receipt.taskId = taskId; receipt.parentRequestId = parent.id;
  record(mode === 'legacy' ? 'nativeAutomationResult' : 'nativeAggregateAutomationResult-' + mode, { executionId: String(executionId), taskId, parentRequestId: parent.id, nativeExitCode: output.exitCode, callbackReplayHarmless: true });
}
async function runBusiness() {
  let container = null, nrApi = null, rdApi = null;
  try {
    receipt.sources = { netratel: child.execFileSync('git', ['rev-parse', 'HEAD'], { cwd: nrSource, encoding: 'utf8' }).trim(), rateldesk: child.execFileSync('git', ['rev-parse', 'HEAD'], { cwd: rdSource, encoding: 'utf8' }).trim() };
    nrApi = await owner(product('netratel')); rdApi = await owner(product('rateldesk'));
    const nrRows = await apiJson(nrApi, '/api/v1/admin/system-connections');
    const rdRows = await apiJson(rdApi, '/api/v1/admin/system-connections');
    requireProof(state.pairing?.incidentMapping?.id && state.pairing?.automationOnlyMapping?.id, 'Actual rendered pairing evidence must identify both explicitly saved mappings');
    const incident = nrRows.find(r => r.mapping?.id === state.pairing.incidentMapping.id && r.mapping.createIncidents && String(r.status).toLowerCase() === 'connected');
    const automation = rdRows.find(r => r.mapping?.id === state.pairing.automationOnlyMapping.id && r.mapping.runAutomation && !r.mapping.createIncidents && String(r.status).toLowerCase() === 'connected');
    requireProof(incident && automation, 'Both actual requested business capabilities must have saved authorized mappings');
    requireProof(Number(incident.mapping.netRatelTenantId) === Number(automation.mapping.netRatelTenantId), 'Bounded fixture mappings must select the same existing NetRatel tenant');
    const baseline = sql('netratel', 'SELECT json_build_object(\'agents\',(SELECT count(*) FROM "Agents"),\'runs\',(SELECT count(*) FROM "JobRuns"),\'actions\',(SELECT count(*) FROM "FlowActions"))');
    requireProof(baseline.agents === 0 && baseline.runs === 0 && baseline.actions === 0, 'Disposable business acceptance requires no seeded agent, execution or Flow action');
    container = await startClient(nrApi, Number(incident.mapping.netRatelTenantId));
    const sample = await until('Actual enrolled Client admitted disk telemetry', async () => {
      const samples = await apiJson(nrApi, '/api/v2/agent-telemetry');
      const current = samples.find(s => s.tenantId === Number(incident.mapping.netRatelTenantId) && s.isAuthoritative);
      if (!current) return null;
      const disk = current.disks.find(d => d.collectionQuality === 1 && typeof d.totalBytes === 'number' && typeof d.freeBytes === 'number' && d.totalBytes > 0 && d.freeBytes >= 0 && d.collectionId && d.collectedAtUtc);
      if (!disk) return null;
      const committed = sql('netratel', `SELECT json_build_object('owners',count(*),'heartbeat',COALESCE(min(o."LastHeartbeatSequence"),0),'registration',COALESCE(min(s."CommittedRegistrationOrdinal"),0)) FROM "ClientConnectionOwners" o JOIN "MonitoringEvidenceStreams" s ON s."TenantId"=o."TenantId" AND s."AgentId"=o."AgentId" AND s."ConnectionId"=o."ConnectionId" AND s."ConnectionEpoch"=o."ConnectionEpoch" WHERE o."AgentId"=${literal(current.agentId)}::uuid AND o."Active" AND s."Active" AND o."PresenceExpiresAtUtc">clock_timestamp() AND o."AuthenticationExpiresAtUtc">clock_timestamp()`);
      return committed.owners === 1 && committed.heartbeat > 0 && committed.registration > 0 ? { ...current, disk } : null;
    }, 60);
    record('actualNativeClientAdmission', { agentId: sample.agentId, diskScope: sample.disk.scope, actualCollectionId: sample.disk.collectionId });
    await actualIncident(nrApi, rdApi, incident, sample);
    await actualAutomation(nrApi, rdApi, automation, sample);
    await actualAutomation(nrApi, rdApi, automation, sample, 'explicit');
    await actualAutomation(nrApi, rdApi, automation, sample, 'ha');
    await require('./self_service_pair')({ runtimeRoot, fixture, state, nrApi, rdApi, connection: automation, sample, apiJson, sql, literal,
      until, requireProof, control, dockerCall, record, evidence });
    // Normal process restart; read preserved real histories after current owner login.
    child.execFileSync('python3', [path.join(__dirname, 'native_pair.py'), 'restart', 'netratel'], { env: process.env, timeout: 90000, stdio: 'ignore' });
    child.execFileSync('python3', [path.join(__dirname, 'native_pair.py'), 'restart', 'rateldesk'], { env: process.env, timeout: 90000, stdio: 'ignore' });
    await nrApi.dispose(); await rdApi.dispose(); nrApi = await owner(product('netratel')); rdApi = await owner(product('rateldesk'));
    const preserved = await apiJson(rdApi, '/api/v1/request-tasks/' + receipt.taskId);
    requireProof(preserved.orchestratorExecutionId === receipt.executionId && preserved.lastAutomationStatus === 'succeeded', 'Restart must preserve actual task execution/result history');
    const sensorCount = process.env.PAIRING_AUTHORED_REPORTS === '1' ? 2 : 0;
    const durable = counts(); requireProof(durable.rateldesk.receipts === 1 + sensorCount && durable.rateldesk.incidents === 2 + sensorCount && durable.netratel.jobs === 13, 'Restart must preserve the original receiver incident/receipt, one correlated self-service failure incident and all native runs');
    const originalIncident = sql('rateldesk', `SELECT json_build_object('count',count(*)) FROM "Tickets" WHERE "Discriminator"='Incident' AND "Id"=${literal(receipt.incidentId)}`);
    requireProof(originalIncident.count === 1, 'The original managed receiver incident remains unique and retained');
    receipt.incidentCount = durable.rateldesk.incidents; receipt.receiptCount = durable.rateldesk.receipts;
    receipt.historyPreserved = true; record('historyPreserved');
    if (process.env.PAIRING_AUTOMATION_TRACEABILITY === '1') {
      receipt.automationTraceability = await require('./automation_traceability_pair')({ runtimeRoot, fixture, state, nrApi, rdApi,
        connection: incident, sample, apiJson, sql, literal, until, requireProof, control, dockerCall, record, evidence, counts });
      const extended = counts();
      requireProof(extended.rateldesk.incidents === 3 + sensorCount && extended.rateldesk.receipts === 2 + sensorCount && extended.rateldesk.tasks === 9 &&
        extended.netratel.jobs === 15, 'Extended proof must preserve original histories and add exactly one parent/child execution and incident/report/receipt');
      receipt.incidentCount = 3 + sensorCount; receipt.receiptCount = 2 + sensorCount;
      safeJson(path.join(evidence, 'receipt.json'), receipt);
    }
  } catch (error) {
    await captureIncidentFailure(nrApi);
    fs.writeFileSync(path.join(evidence, 'private-failure.log'), String(error.stack || error).slice(0, 8192), { mode: 0o600 });
    receipt.results.push({ stage: 'actualBusinessAcceptance', status: 'failed', ...safeFailure(error) });
    safeJson(path.join(evidence, 'receipt.json'), receipt); throw error;
  } finally {
    if (nrApi) await nrApi.dispose(); if (rdApi) await rdApi.dispose();
    if (container) {
      const logs = dockerCall(['logs', container]); fs.writeFileSync(path.join(evidence, 'private-native-client.log'), logs, { mode: 0o600 });
      dockerCall(['rm', '-f', container]);
      requireProof(!dockerCall(['ps', '-aq', '--filter', 'name=^/' + container + '$']).trim(), 'Owned native Client must be positively removed');
      receipt.cleanupComplete = true; safeJson(path.join(evidence, 'receipt.json'), receipt);
    }
  }
}
if (require.main === module) {
  (process.argv[2] === 'proxy' ? runProxy() : process.argv[2] === 'provider-proxy' ? runProxy('netratel') : runBusiness()).catch(error => { console.error('Actual business fixture failed: ' + JSON.stringify(safeFailure(error))); process.exitCode = 1; });
}
module.exports = { control, counts, sql, runBusiness };
