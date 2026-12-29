// Opt-in extension of the existing owned source-pair fixture. Only normal owner
// APIs perform writes; SQL independently reads committed authority and history.
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

module.exports = async function automationTraceabilityPair(h) {
  const { nrApi, rdApi, connection, sample, apiJson, sql, literal, until, requireProof, control, record,
    runtimeRoot, state, evidence } = h;
  const tenant = Number(connection.mapping.netRatelTenantId);
  const mappingId = crypto.randomUUID();
  const mapping = { ...connection.mapping, id: mappingId, name: 'Synthetic automation traceability',
    createIncidents: true, runAutomation: true, useIncidentTemplates: true };
  await apiJson(rdApi, `/api/v1/admin/system-connections/${connection.pairId}/mappings/${mappingId}`, mapping, 'PUT');
  const flowBase = `/api/v1/tenants/${tenant}/flows`;
  const connector = await until('Both directions share one approved mapping', async () =>
    (await apiJson(nrApi, flowBase + '/connectors')).find(x => x.id === mappingId && x.canExecute));
  let selectedQueue;
  if (process.env.PAIRING_NAMED_QUEUES === '1') {
    const approvals = `/api/v1/admin/system-connections/${connection.pairId}/mappings/${mappingId}/incident-queues`;
    const directory = `${flowBase}/connectors/${mappingId}/support-groups?revision=${connector.revision}`;
    const groups = [];
    for (const name of ['Synthetic North', 'Synthetic South']) {
      const group = await apiJson(rdApi, '/api/v1/support/groups/', {
        name, owningOrganizationId: mapping.ratelDeskOrganizationId, isEnabled: true, notifyMembersOnAssignment: false
      }, 'POST');
      groups.push({ id: group.id, name });
    }
    const before = await apiJson(nrApi, directory);
    requireProof(before.groups.length === 0, 'New groups must not be offered before approval');
    const snapshot = await apiJson(rdApi, approvals);
    requireProof(groups.every(group => snapshot.candidates.some(candidate => candidate.id === group.id)),
      'Both queues must be eligible for this mapping');
    await apiJson(rdApi, approvals, { expectedRevision: snapshot.revision, supportGroupIds: groups.map(x => x.id) }, 'PUT');
    const approved = await apiJson(rdApi, approvals);
    requireProof(approved.approved.length === 2 && approved.approved.every(item => item.eligible),
      'The saved mapping must have two eligible approvals');
    const refreshed = await apiJson(nrApi, directory);
    requireProof(refreshed.groups.length === 2 && groups.every(group =>
      refreshed.groups.some(candidate => candidate.id === group.id && candidate.name === group.name)),
      'The unchanged connector must discover both approved groups after refresh');
    const found = await apiJson(nrApi, directory + '&q=South');
    requireProof(found.groups.length === 1 && found.groups[0].id === groups[1].id, 'Search must resolve one approved group');
    selectedQueue = found.groups[0];
  }
  const defaults = await apiJson(rdApi, '/api/v1/internal-incident-templates/defaults/system-job-failure/draft');
  const saved = await apiJson(rdApi, '/api/v1/internal-incident-templates/', {
    ...defaults, name: 'Synthetic internal directory failure', organizationId: mapping.ratelDeskOrganizationId
  }, 'POST');
  const presentation = await apiJson(rdApi, `/api/v1/internal-incident-templates/${saved.id}/publish`,
    { expectedVersion: saved.version, retired: false }, 'POST');
  const cataloguePath = `/api/v2/tenants/${tenant}/connectors/rateldesk/${mappingId}/incident-templates`;
  const beforeBrowse = h.counts();
  const catalogue = await apiJson(nrApi, cataloguePath);
  requireProof(catalogue.catalogueState === 'available' && catalogue.templates.some(x =>
    JSON.stringify(x.presentation) === JSON.stringify(presentation)), 'The bounded connector must expose the exact approved published revision');
  const preview = await apiJson(nrApi, cataloguePath + '/preview', { presentation, sourceKind: 'job' }, 'POST');
  requireProof(preview.plainText.includes('5 of 5 targets failed') && preview.plainText.includes('List requested directory'),
    'Read-only provider preview must render the shared five-target synthetic fixture');
  requireProof(JSON.stringify(h.counts()) === JSON.stringify(beforeBrowse), 'Catalogue and preview must have no business effects');

  const failure = selectedQueue
    ? "printf '\\033[31mNo such file or directory\\033[0m\\n' >&2; exit 2"
    : 'ls /synthetic-automation-directory-does-not-exist';
  const name = 'Synthetic directory automation';
  const query = '?organizationId=' + encodeURIComponent(mapping.ratelDeskOrganizationId) + '&connectionId=' + mappingId;
  const created = await apiJson(rdApi, '/api/v1/admin/orchestration/catalog/request-definitions' + query,
    { name, folderPath: '/', tenantId: tenant, target: { version: 1, source: 2, agentIds: [sample.agentId] },
      runner: 'bash', command: "printf '%s\\n' 'Early successful directory preparation'", executionPolicy: { threadCount: 1, nodeFailurePolicy: 1 }, inputs: [] }, 'POST');
  const jobId = String(created.orchestrationJobDefinitionId);
  for (let ordinal = 2; ordinal <= 6; ordinal++)
    await apiJson(nrApi, `/api/v1/jobs/${jobId}/steps`, { ordinal, type: 0, runner: 'bash',
      command: ordinal === 6 ? failure : "printf '%s\\n' 'Successful preparation'",
      scriptId: null, payloadJson: null, enabled: true }, 'POST');
  const trigger = { id: crypto.randomUUID(), kind: 7, name: 'Directory job failed', position: { x: 0, y: 0 },
    executionTrigger: { sources: [1], outcomes: [2], scope: 2, definitionReferences: [{ sourceKind: 1, id: jobId }], aggregateCorrelatedEvents: true } };
  const action = { id: crypto.randomUUID(), kind: 4, name: 'Create internal directory report', position: { x: 250, y: 0 },
    connectorId: mappingId, connectorRevision: connector.revision, incidentPresentation: presentation, supportGroup: selectedQueue };
  const graph = { schemaVersion: 2, nodes: [trigger, action], edges: [{ id: crypto.randomUUID(),
    sourceNodeId: trigger.id, sourcePort: 'event', targetNodeId: action.id, targetPort: 'in' }], viewport: { scale: 1 } };
  requireProof((await apiJson(nrApi, flowBase + '/validate', graph, 'POST')).valid, 'Explicit incident action must validate before publication');
  let flow = await apiJson(nrApi, flowBase, { name: 'Synthetic directory incident', useTemplate: false }, 'POST');
  flow = await apiJson(nrApi, `${flowBase}/${flow.id}/draft`, { expectedRevision: flow.revision, name: flow.name, graph }, 'PUT');
  await apiJson(nrApi, `${flowBase}/${flow.id}/publish`, { expectedRevision: flow.revision }, 'POST');
  flow = await apiJson(nrApi, `${flowBase}/${flow.id}`);
  await apiJson(nrApi, `${flowBase}/${flow.id}/enabled`, { expectedRevision: flow.revision, enabled: true }, 'PUT');
  const templateId = crypto.randomUUID();
  const service = await apiJson(rdApi, '/api/v1/services/', { name: 'Synthetic directory service', description: 'Owned isolated failure',
    allowedCustomerIds: [], allowedOrganizationIds: [mapping.ratelDeskOrganizationId] }, 'POST');
  const form = await apiJson(rdApi, '/api/v1/request-forms/', { serviceId: service.id, title: name, description: 'Owned isolated failure',
    organizationId: mapping.ratelDeskOrganizationId, allowedOrganizationIds: [mapping.ratelDeskOrganizationId], releaseStatus: 1,
    jsonSchema: JSON.stringify({ fields: [], tasks: [{ id: templateId, name: 'Check requested directory', order: 1, type: 'automation',
      autoStart: true, dependsOn: [], expectedRuntimeMinutes: 1, graceRuntimeMinutes: 0, isCritical: false, failurePolicy: 'Continue', maxRetries: 0 }] }) }, 'POST');
  await apiJson(rdApi, '/api/v1/admin/orchestration/bindings', { systemConnectionId: mappingId, requestFormId: form.id,
    taskTemplateId: templateId, orchestrationRequestDefinitionId: String(created.requestDefinitionId),
    orchestrationRequestDefinitionName: name, orchestrationJobDefinitionId: jobId, orchestrationJobDefinitionName: name }, 'POST');
  await control('arm-trace');
  await control('hold-terminal-callbacks');
  const submitted = await apiJson(rdApi, '/api/v1/self-service/requests', { requestFormId: form.id, title: name,
    description: 'Deliberate disposable directory failure', payloadJson: '{}' }, 'POST');
  const accepted = await until('Original incident commits and sender recovers the lost success', async () => {
    const rows = sql('rateldesk', `SELECT COALESCE(json_agg(json_build_object('incidentId',r."IncidentId",'accepted',r."AcceptedJson",'plainText',p."PlainText",'context',p."ContextJson")), '[]'::json) FROM "IncidentCreateReceipts" r JOIN "AutomationIncidentReports" p ON p."IncidentId"=r."IncidentId" WHERE r."SourceNamespaceId"=${literal(mappingId)}::uuid`);
    requireProof(rows.length <= 1, 'One aggregate action must retain one incident/report');
    if (rows.length === 0) return null;
    const runs = await apiJson(nrApi, `${flowBase}/${flow.id}/runs`);
    if (runs.length !== 1 || runs[0].status !== 4) return null;
    const detail = await apiJson(nrApi, `${flowBase}/${flow.id}/runs/${runs[0].id}`);
    requireProof(detail.actions.length === 1 && detail.actions[0].status === 4, 'Incident delivery must succeed independently of source failure');
    return { ...rows[0], flowRunId: runs[0].id };
  }, 120);
  const wire = JSON.parse(accepted.accepted), context = JSON.parse(accepted.context), receipt = wire.integrationReceipt;
  requireProof(receipt.contractVersion === (selectedQueue ? 'rateldesk.incident-create.v3' : 'rateldesk.incident-create.v2') && receipt.originRelation.status === 'linked' &&
    receipt.originRelation.sourceRequestId === submitted.requestId && receipt.presentation.contentDigest === presentation.contentDigest,
    'Accepted receipt must bind the exact native action, pinned revision and trusted source request');
  requireProof(context.origin.request.reference === submitted.trackingId && context.origin.submittedBy?.displayName &&
    context.origin.requestedFor?.displayName && context.origin.service.name === service.name,
    'Authoritative source and separate human identities must survive admission and delivery without a submission key');
  requireProof(context.targets.length === 1 && context.targets[0].failedSteps.some(s => s.ordinal === 6 && s.exitCode === 2 &&
    s.errorExcerpt?.includes('No such file or directory') && !s.errorExcerpt.includes('\u001b')), 'A later native failed activity must retain its own exit code and permitted stderr');
  requireProof(accepted.plainText.includes('1 of 1 targets failed') && accepted.plainText.includes(submitted.trackingId) &&
    !wire.subject.includes('No such file'), 'Internal diagnostics and the customer-safe subject must remain separate');
  if (selectedQueue) {
    const stored = sql('rateldesk', `SELECT json_build_object('ticket',t."AssignedSupportGroupId",'receipt',r."AssignedSupportGroupId")
      FROM "Tickets" t JOIN "IncidentCreateReceipts" r ON r."IncidentId"=t."Id" WHERE t."Id"=${literal(accepted.incidentId)}`);
    requireProof(stored.ticket === selectedQueue.id && stored.receipt === selectedQueue.id &&
      receipt.assignedSupportGroupId === selectedQueue.id, 'The selected queue must match the ticket and both receipts');
    record('namedQueueDelivery', { approved: 2, selected: selectedQueue.id, incidentId: accepted.incidentId });
  }
  const beforeReplay = h.counts();
  const replay = await control('replay-trace');
  requireProof(JSON.stringify(replay.receipt) === JSON.stringify(wire) && JSON.stringify(beforeReplay) === JSON.stringify(h.counts()),
    'Original incident replay must return the exact stored acceptance without duplicate effects');
  await control('release-terminal-callbacks');
  const task = await until('Original failed source outcome remains failed after successful delivery', async () => {
    const tasks = await apiJson(rdApi, '/api/v1/request-tasks/?requestId=' + submitted.requestId);
    return tasks.items?.length === 1 && tasks.items[0].lastAutomationStatus === 'failed' ? tasks.items[0] : null;
  });
  const detailedTask = await apiJson(rdApi, '/api/v1/request-tasks/' + task.id);
  const runId = String(detailedTask.orchestratorExecutionId);
  requireProof(runId === context.jobExecution?.runId && detailedTask.lastAutomationStatus === 'failed',
    'The task detail must retain the same failed native attempt accepted into the report');
  const original = await apiJson(nrApi, '/api/v1/jobruns/' + runId);
  requireProof(original.status === 3 && original.isAggregate && original.targetCount === 1, 'Successful incident delivery must preserve the failed native aggregate');
  for (const ticketId of [submitted.requestId, accepted.incidentId]) {
    const relations = await apiJson(rdApi, `/api/v1/tickets/${ticketId}/relations/`);
    requireProof(relations.items.filter(x => x.relationType === 2).length === 1, 'Both ticket workspaces must read the same reciprocal relation');
  }
  for (const reference of [submitted.trackingId, receipt.trackingId]) {
    const found = await until('Verified local external-reference projection catches up', async () => {
      const result = await apiJson(nrApi, '/api/v1/global-search/automation?q=' + encodeURIComponent(reference));
      return result.totalCount === 3 ? result : null;
    });
    requireProof(found.items.some(x => x.url === `/jobs/${jobId}/runs/${runId}`) &&
      found.items.some(x => x.url === `/requests?search=${context.nativeRequestId}`) &&
      found.items.some(x => x.url === `/flows?tenantId=${tenant}&run=${accepted.flowRunId}`), 'Both references must locate three distinct permitted native resources');
  }
  const proof = { sourceRequestId: submitted.requestId, sourceReference: submitted.trackingId, nativeRequestId: context.nativeRequestId,
    jobId, runId, flowRunId: accepted.flowRunId, incidentId: accepted.incidentId, incidentReference: receipt.trackingId,
    sourceOutcome: 'Failed', deliveryOutcome: 'Succeeded', nativeTargets: 1, syntheticPreviewTargets: 5, failedOrdinal: 6, childExitCode: 2,
    selectedQueue, presentation, fingerprint: receipt.fingerprint, replayStable: true, linked: true, resourcesPerReference: 3 };
  record('automationTraceabilityHttp', proof);
  await rendered(h, { tenant, jobId, runId, flowId: flow.id, actionId: action.id, flowRunId: accepted.flowRunId,
    sourceRequestId: submitted.requestId, sourceReference: submitted.trackingId, incidentId: accepted.incidentId,
    incidentReference: receipt.trackingId, nativeRequestId: context.nativeRequestId });
  fs.writeFileSync(path.join(evidence, 'automation-traceability.json'), JSON.stringify(proof, null, 2), { mode: 0o600 });
  record('automationTraceability', proof);
  return proof;
};

async function rendered(h, ids) {
  const { chromium, expect } = require(path.join(h.runtimeRoot, 'browser/node_modules/@playwright/test'));
  const { product, login, resizeForVisualCapture } = require('./browser_pair');
  const browser = await chromium.launch({ headless: true });
  const modes = ['light', 'dark'].flatMap(theme => [{ theme, width: 1440, height: 1000, custom: false, zoom: 1 },
    { theme, width: 390, height: 844, custom: false, zoom: 1 }, { theme, width: 1440, height: 1000, custom: true, zoom: 1 },
    { theme, width: 1440, height: 1000, custom: false, zoom: 2 }]);
  const batches = [1, 2].map(zoom => ({ zoom, modes: modes.filter(mode => mode.zoom === zoom) }));
  // The real issuer permits 20 requests per minute. Begin a fresh window after
  // the HTTP journey, then reuse loaded pages: catalogue/preview only once per
  // browser context (12 token requests across the complete eight-mode matrix).
  await new Promise(resolve => setTimeout(resolve, 60_000));
  try {
    for (const batch of batches) {
      const profile = path.join(h.fixture, 'traceability-zoom-profile');
      const extension = path.join(process.env.RATELDESK_PAIRING_SOURCE_ROOT, 'tests/ux/native-zoom-extension');
      const options = { viewport: { width: 1440, height: 1000 }, colorScheme: 'light', ignoreHTTPSErrors: true };
      const context = batch.zoom === 2 ? await chromium.launchPersistentContext(profile, { ...options, channel: 'chromium',
        headless: true, args: [`--disable-extensions-except=${extension}`, `--load-extension=${extension}`] }) : await browser.newContext(options);
      try {
        const nr = product('netratel'), rd = product('rateldesk');
        const job = await context.newPage(); job.setDefaultTimeout(30000);
        await login(job, nr); await job.goto(nr.web + `/jobs/${ids.jobId}/runs/${ids.runId}`);
        const incident = await context.newPage(); incident.setDefaultTimeout(30000);
        await login(incident, rd); await incident.goto(rd.web + `/incidents/${ids.incidentId}`);
        await expect(incident.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
        const automationTab = incident.getByRole('tab', { name: 'Automation', exact: true });
        const messages = incident.getByRole('tabpanel', { name: 'Messages', exact: true });
        await expect(messages.getByRole('button', { name: 'Staff automation report and source links' })).toBeVisible();
        await expect(messages.frameLocator('iframe').getByText('1 of 1 targets failed', { exact: false })).toBeVisible();
        await automationTab.click();
        await expect(automationTab).toHaveAttribute('aria-selected', 'true');
        const editor = await context.newPage(); editor.setDefaultTimeout(30000);
        await editor.goto(nr.web + `/flows?tenantId=${ids.tenant}&draftId=${ids.flowId}&nodeId=${ids.actionId}`);
        await resizeForVisualCapture(editor, { width: 1440, height: 1000 });
        const fields = editor.getByTestId('flow-incident-presentation');
        await fields.waitFor({ state: 'visible' });
        await fields.getByText("Loading report options…", { exact: true }).waitFor({ state: 'hidden' });
        await expect(fields.getByLabel('Use RatelDesk incident template', { exact: true })).toBeChecked();
        const preview = fields.getByRole('button', { name: 'Preview report', exact: true });
        await preview.focus(); await expect(preview).toBeFocused(); await editor.keyboard.press('Enter');
        const reportDialog = editor.getByTestId('incident-report-dialog');
        await expect(reportDialog.getByText('Primary incident description · Messages', { exact: true })).toBeVisible();
        const staffFrame = 'iframe[title="Read-only internal incident report preview"]';
        const staffPreview = reportDialog.frameLocator(staffFrame);
        await expect(staffPreview.getByText('5 of 5 targets failed', { exact: false }).first()).toBeVisible();
        const history = await context.newPage(); history.setDefaultTimeout(30000);
        await history.goto(nr.web + `/flows?tenantId=${ids.tenant}&run=${ids.flowRunId}`);
        await expect(history.getByTestId('flow-run-result')).toContainText('Succeeded');
        const surfaces = [{ name: 'netratel', page: job }, { name: 'rateldesk', page: incident },
          { name: 'template', page: editor }, { name: 'flow-history', page: history }];
        for (const mode of batch.modes) {
          for (const surface of surfaces) {
            const page = surface.page;
            await page.bringToFront(); await page.emulateMedia({ colorScheme: mode.theme });
            await resizeForVisualCapture(page, { width: mode.width, height: mode.height });
            if (mode.zoom === 2) {
              await expect.poll(() => context.serviceWorkers().length).toBeGreaterThan(0);
              await context.serviceWorkers()[0].evaluate(async url => {
                const tab = (await chrome.tabs.query({})).find(x => x.url === url);
                await chrome.tabs.setZoom(tab.id, 2);
                if (await chrome.tabs.getZoom(tab.id) !== 2) throw new Error('Native browser zoom was not applied');
              }, page.url());
              await expect.poll(() => page.evaluate(() => innerWidth)).toBe(mode.width / 2);
            }
            await expect(page.locator('html')).toHaveAttribute(surface.name === 'rateldesk' ? 'data-helpdesk-theme' : 'data-netratel-theme', mode.theme);
            const palette = mode.custom ? await page.addStyleTag({ content: ':root{--mud-palette-primary:#6868aa;--mud-palette-divider:#9381aa}' }) : null;
            if (surface.name === 'template') {
              await expect(preview).toBeEnabled();
              expect(await preview.evaluate(element => parseFloat(getComputedStyle(element).borderTopWidth))).toBeGreaterThan(0);
              await reportDialog.locator(staffFrame).scrollIntoViewIfNeeded();
              const summary = staffPreview.getByText('5 of 5 targets failed', { exact: false }).first();
              await summary.scrollIntoViewIfNeeded();
              await expect(summary).toBeInViewport();
              await expect.poll(async () => {
                const surface = await reportDialog.evaluate(element => getComputedStyle(element).backgroundColor);
                return await staffPreview.locator('body').evaluate(element => getComputedStyle(element).backgroundColor) === surface;
              }).toBe(true);
              await expect.poll(async () => {
                const divider = await reportDialog.evaluate(element => getComputedStyle(element).borderTopColor);
                return await staffPreview.locator('td').first().evaluate(element => getComputedStyle(element).borderTopColor) === divider;
              }).toBe(true);
            } else {
              const native = surface.name !== 'rateldesk';
              const region = page.getByRole('region', { name: native ? 'Related automation resources' : 'Automation reports', exact: true });
              await expect(region).toBeVisible(); await expect(region).toContainText(ids.sourceReference);
              await expect(region).toContainText(native ? ids.incidentReference : '1 of 1 targets failed');
              const link = region.getByRole('link').first(); await link.focus(); await expect(link).toBeFocused();
              expect(await link.evaluate(element => getComputedStyle(element).textDecorationLine)).toContain('underline');
            }
            await capture(page, path.join(h.evidence, `traceability-${surface.name}-${mode.theme}-${mode.width}${mode.custom ? '-custom' : ''}-${mode.zoom}x.png`), mode.zoom);
            if (palette) await palette.evaluate(element => element.remove());
          }
        }
      } catch (error) {
        await Promise.allSettled(context.pages().map((page, index) => capture(page,
          path.join(h.evidence, `traceability-failure-${batch.zoom}x-${index}.png`), batch.zoom)));
        throw error;
      } finally { await context.close(); if (batch.zoom === 2) fs.rmSync(profile, { recursive: true, force: true }); }
    }
  } finally { await browser.close(); }
}

async function capture(page, file, zoom) {
  if (zoom !== 2) return page.screenshot({ path: file, fullPage: true, animations: 'disabled',
    mask: [page.locator('input[type=password], [data-sensitive]')] });
  const mask = await page.addStyleTag({ content: 'input[type=password], [data-sensitive] { visibility: hidden !important; }' });
  const session = await page.context().newCDPSession(page);
  try {
    const surface = await session.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: false });
    fs.writeFileSync(file, Buffer.from(surface.data, 'base64'), { mode: 0o600 });
  } finally { await session.detach(); await mask.evaluate(element => element.remove()); }
}
