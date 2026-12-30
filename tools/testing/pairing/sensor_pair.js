// Disposable HTTP endpoint, real scheduled Server worker, the very same published
// Flow as the enrolled disk and a real paired receiver. No manual probe or DB writes.
'use strict';
const http = require('node:http');
const os = require('node:os');
const crypto = require('node:crypto');
const { once } = require('node:events');
const { isDeepStrictEqual } = require('node:util');

module.exports = async function sensorPair(h) {
  const { nrApi, rdApi, tenant, flowBase, flow, version, sensorPin, apiJson, until,
    sql, literal, record, requireProof, counts, mapping, sensorQueue, control } = h;
  const address = Object.values(os.networkInterfaces()).flat().find(n => n.family === 'IPv4' && !n.internal &&
    /^(?:10\.|172\.(?:1[6-9]|2\d|3[01])\.|192\.168\.)/.test(n.address))?.address;
  requireProof(address, 'A private interface is required for the scoped synthetic probe');
  let responseStatus = 503;
  const path = '/health-' + crypto.randomUUID();
  const server = http.createServer((request, response) => {
    response.writeHead(request.method === 'GET' && request.url === path ? responseStatus : 404);
    response.end();
  });
  server.listen(0, address);
  await once(server, 'listening');
  try {
    const base = '/api/v2/tenants/' + tenant + '/sensors';
    const settings = {
      name: 'Paired scheduled HTTP', source: { kind: 1 },
      target: { type: 'http', url: 'http://' + address + ':' + server.address().port + path },
      enabled: true, pollIntervalSeconds: 15, timeoutSeconds: 9,
      conditions: [{ conditionId: crypto.randomUUID(), name: 'Availability', breachCount: sensorQueue ? 3 : 2, recoveryCount: 1,
        publishedFlowVersionId: version.id }]
    };
    const before = counts();
    const review = await apiJson(nrApi, base + '/target-approval?privateNetworks=' +
      encodeURIComponent(address + '/32'), settings, 'POST');
    requireProof(review.suggestedApproval, 'Require approval of the exact isolated target');
    await apiJson(nrApi, base + '/target-policies/' + crypto.randomUUID(),
      { expectedRevision: 0, approval: review.suggestedApproval }, 'PUT');
    if (sensorQueue) await control('arm-sensor');
    const start = new Date(Date.now() - 1000).toISOString();
    const definition = await apiJson(nrApi, base, settings, 'POST');
    const sensor = base + '/' + definition.sensorId;
    requireProof(definition.settings.conditions[0].publishedFlowVersionId === version.id,
      'Both sources must execute the same approved immutable Flow version');
    record('scheduledSensorEnabled', { sensorId: definition.sensorId, flowVersionId: version.id });

    async function scheduled(outcome, minimum, timeout = 100) {
      return until('Scheduled HTTP measurements', async () => {
        const query = new URLSearchParams({ limit: 100, fromUtc: start, toExclusiveUtc: new Date().toISOString() });
        const page = await apiJson(nrApi, sensor + '/history?' + query);
        const status = outcome === 1 ? 200 : 503;
        const matches = page.items.filter(row => row.trigger === 0 && row.definitionRevision === definition.revision &&
          row.result.outcome === outcome && row.result.measurements.httpStatus === status);
        const observed = new Set(matches.map(row => row.pollId)).size;
        if (observed >= minimum) return observed;
        if (minimum > 10) await new Promise(resolve => setTimeout(resolve, 5000));
        return false;
      }, timeout);
    }
    const incidents = new Set(), occurrences = new Set(), runs = new Set();
    async function verifyDelivery(stage) {
      const alert = await until('Scheduled incident delivery and reconciliation', async () => {
        const alerts = await apiJson(nrApi, sensor + '/alerts');
        requireProof(alerts.length <= 1, 'One sensor condition has at most one active occurrence');
        return alerts[0]?.flowRunId && !occurrences.has(alerts[0].occurrenceId) ? alerts[0] : null;
      }, 110);
      const runId = alert.flowRunId;
      const detail = await until('Completed sensor Flow', async () => {
        const run = await apiJson(nrApi, flowBase + '/' + flow.id + '/runs/' + runId);
        return run.run.status === 4 ? run : null;
      }, 90);
      requireProof(detail.actions.length === 1 && detail.actions[0].status === 4, 'Only the sensor branch may deliver');
      const id = detail.actions[0].receipt.incidentId;
      const stored = sql('rateldesk', `SELECT json_build_object('title',t."Title",'body',t."OriginalEmailHtml",
        'text',t."OriginalEmailText",'description',t."Description",'queue',t."AssignedSupportGroupId",
        'staff',p."Html",'context',p."ContextJson"::json,'pin',p."PresentationJson"::json,
        'receipt',r."AcceptedJson"::json->'integrationReceipt')
        FROM "Tickets" t JOIN "AutomationIncidentReports" p ON p."IncidentId"=t."Id"
        JOIN "IncidentCreateReceipts" r ON r."IncidentId"=t."Id"
        WHERE t."Id"=${literal(id)} AND p."SourceRequestId" IS NULL AND p."FlowRunId"=${literal(runId)}`);
      const prepared = sql('netratel', `SELECT a."PreparedJson" FROM "FlowActions" a JOIN "FlowRuns" f ON f."Id"=a."RunId"
        WHERE f."Id"=${literal(runId)}::uuid AND f."OccurrenceId"=${literal(alert.occurrenceId)}::uuid`);
      const report = prepared.authoredReport;
      const { context, receipt } = stored;
      requireProof(receipt.contractVersion === 'rateldesk.incident-create.v4' && receipt.sourceNamespaceId === mapping.id &&
        receipt.incidentId === id && receipt.flowRunId === runId && receipt.actionId === prepared.actionNodeId &&
        receipt.originRelation.status === 'not-applicable' && stored.queue === (sensorQueue?.id ?? null) &&
        (receipt.assignedSupportGroupId ?? null) === stored.queue,
        'Sensor receipt must name the actual mapping, branch, incident and intended queue');
      requireProof(isDeepStrictEqual(context, prepared.presentationPayload.context) && isDeepStrictEqual(stored.pin, sensorPin) &&
        context.sourceKind === 'sensor' && !context.monitoring && context.sensor.httpStatus === 503 &&
        context.alertSource.occurrenceId === alert.occurrenceId && context.definition.id === definition.sensorId &&
        context.links.some(link => link.kind === 'sensor' && link.url.includes(definition.sensorId)) &&
        context.links.some(link => link.kind === 'flow-run' && link.url.includes(runId)),
        'The frozen sensor pin, evidence and source links must match the real occurrence');
      const peek = await apiJson(rdApi, '/api/v1/incidents/' + id + '/peek');
      const staff = await apiJson(rdApi, '/api/v1/tickets/' + id + '/automation-reports');
      requireProof(stored.title === report.subject && stored.title === peek.subject && stored.text === report.primaryText &&
        stored.description === stored.text && peek.text === stored.text && stored.body.includes('Paired scheduled HTTP') &&
        stored.staff.includes('Probe evidence') && stored.staff.includes('503') && !stored.body.includes('Probe evidence') &&
        staff.length === 1 && staff[0].html === stored.staff && !JSON.stringify(stored).includes(path),
        'Keep staff measurements out of the customer view and the private probe URL off the wire');
      incidents.add(id); occurrences.add(alert.occurrenceId); runs.add(runId);
      const after = counts();
      requireProof(incidents.size === occurrences.size && runs.size === incidents.size &&
        after.rateldesk.incidents === before.rateldesk.incidents + incidents.size &&
        after.rateldesk.receipts === before.rateldesk.receipts + incidents.size &&
        after.netratel.flows === before.netratel.flows + incidents.size &&
        after.netratel.actions === before.netratel.actions + incidents.size,
        'Exactly one incident, receipt, run and action per distinct scheduled breach');
      record(stage, { selectedGroup: sensorQueue?.name, incidentId: id, occurrenceId: alert.occurrenceId, runId });
      return receipt.key;
    }
    const failures = await scheduled(2, 3);
    const firstKey = await verifyDelivery('scheduledSensorBreach');
    const during = counts();
    if (sensorQueue) {
      // Count from the confirmed receipt, even if another poll ran during reconciliation.
      const baseline = await scheduled(2, failures);
      const observed = await scheduled(2, baseline + 50, 900);
      requireProof(isDeepStrictEqual(counts(), during), 'An ongoing breach must not cause a second delivery');
      const active = await apiJson(nrApi, sensor + '/alerts');
      requireProof(active.length === 1 && occurrences.has(active[0].occurrenceId) && runs.has(active[0].flowRunId),
        'One uninterrupted breach must retain its original occurrence and Flow run');
      const attempts = (await control('observations')).observations.filter(row => row.key === firstKey);
      requireProof(firstKey && attempts.filter(row => row.committedBeforeLoss).length === 1 &&
        attempts.filter(row => row.method === 'POST').length === 1,
        'The first Sensor response must be lost after commit and reconciled without another create');
      record('scheduledSensorSustained', { initialFailures: baseline, additionalFailures: observed - baseline,
        selectedGroup: sensorQueue.name, committedResponseLost: true, createRequests: 1 });
    }
    responseStatus = 200;
    await scheduled(1, 1);
    await until('Sensor recovery', async () => (await apiJson(nrApi, sensor + '/alerts')).length === 0);
    requireProof(isDeepStrictEqual(counts(), during), 'Recovery must not create another incident');
    record('scheduledSensorRecovery', { httpStatus: 200 });
    responseStatus = 503;
    await verifyDelivery('scheduledSensorRecurrence');
    if (!sensorQueue) await scheduled(2, 5);
    requireProof(incidents.size === 2, 'Recovery followed by a new outage must create a different incident');
    await apiJson(nrApi, sensor + '/pause', { expectedRevision: definition.revision }, 'POST');
    return { incidents, runs };
  } finally {
    server.close();
    server.closeAllConnections();
  }
};
