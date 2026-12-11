import { organizationLookupPage } from './organization-lookup-fixture.mjs';
// Loopback-only deterministic API fixture for real NewWeb presentation routes.
// This is browser presentation evidence, not live Netclaw/AiAssistant or authorization evidence.
import http from 'node:http';
const conversation = '11111111-1111-4111-8111-111111111111';
const actor = 'c0c48409df3ca07e12725a961d4152790fd135c2384a3e3a522282e2bd847178';
let events = [], state = 0, recoveryResult = null, continuation = null, backgroundReports = [], canReplyToScheduledParent = false;
let selectedProvider = 0;
let codexConfigured = false;
let codexConnection;
const codexSetup = '/api/v1/admin/ai-providers/codex';
const codexFixtureId = '33333333-3333-4333-8333-333333333333';
const profiles = [
  { id: '90b1a190-f989-4cf8-ac56-0ce23b566840', kind: 0, name: 'Netclaw', enabled: true, isDefault: false, revision: 3, environment: 0 },
  { id: '22222222-2222-4222-8222-222222222222', kind: 1, name: 'Synthetic OpenAI', enabled: true, isDefault: true,
    model: 'fixture-model', organizationId: 'org', revision: 1, environment: 1, lastVerification: 'Agents read access verified.' }
];
const providerFields = () => selectedProvider === 1 ? { provider: 1, providerProfileId: profiles[1].id } : {};
const capabilityFields = () => selectedProvider === 1 ? { profiles, canViewHistory: true } : {};
let streamOpens = 0, sends = 0, recoveries = 0;
let starts = 0, startAttempts = 0, activeConversation = conversation, loseStartResponse = false, connectionMode = 'verified';
let holdStartResponse = false;
const heldStarts = [];
const startRequests = new Map();
const generalChats = new Map();
const generalRow = (id = conversation, organizationId = 'org', title = 'Synthetic organization planning') => ({ conversationId: id, organizationId, title, guidanceSnapshot: 'Pinned synthetic organization guidance', state, ...providerFields() });
const investigation = () => ({ id: conversation, organizationId: 'org', title: 'Synthetic ticket investigation', ticketId: 'ux-chat', ticketType: 'incidents', contextSnapshot: 'Pinned synthetic ticket and guidance', createdUtc: new Date().toISOString(), state });
let netclawPresentationMode = 'first-run';
let netclawPairResponseStatuses = [];
let netclawTableReview = false;
const streams = new Set();
const tracePayloads = {
  skillArguments: JSON.stringify({ Name: 'example-skill', _rationale: 'Inspect synthetic authentication and token usage' }, null, 2),
  skillResult: '# Example skill\nFull instructions with `code`, emoji 😀 and <script>window.traceExecuted = true</script>.',
  discoveryArguments: '{"query":"synthetic tools"}',
  discoveryResult: JSON.stringify({ tools: Array.from({ length: 300 }, (_, i) => ({ name: `example_tool_${i}`, description: 'Synthetic discovery result retained in full' })) })
};
const diskTable = '| Host | Total | Free | Sample time (UTC) |\n| :--- | ---: | ---: | :---: |\n| node-01 | 39.2 GiB | **17.8 GiB** | `16:40:36` |\n| node-02-with-a-long-synthetic-host-name.example.test | 128 GiB | | `a\\|b` |';
const emptyTable = 'Source | Rows\n--- | ---:\nEmpty synthetic dataset | 0';
const tableReply = `# Capacity report\n\n${diskTable}\n\nOnly the selected table is copied.\n\n${emptyTable}\n\nRaw output stays inert: <img src=x onerror=alert(1)>\n\n\`\`\`markdown\n| Example |\n| --- |\n| fenced table |\n\`\`\``;
function event(type, text, extra = {}) {
  const value = { Id: crypto.randomUUID(), ConversationId: activeConversation, Sequence: events.length + 1,
    Type: type, Text: text, CreatedUtc: new Date().toISOString(), ...extra };
  events.push(value);
  for (const stream of streams) stream.write(`id: ${value.Sequence}\nevent: chat\ndata: ${JSON.stringify(value)}\n\n`);
  return value;
}
function completeChildTurn(turnNumber, children, outcome = 'completed', quiet = false) {
  const OperatorMessageId = events.findLast(item => item.Type === 'operator').ClientMessageId;
  event('turn_completed', 'Native turn completed.', { MetadataJson: JSON.stringify({
    Version: 1, OperatorMessageId, TurnNumber: turnNumber, TurnOutcome: outcome, QuietEnd: quiet,
    OpenChildRunIds: children, ChildSnapshotKnown: true,
    ObservationExpiresAtUtc: new Date(Date.now() + 3600000).toISOString()
  }) });
  state = children.length ? 5 : 0;
  recoveryResult = children.length ? `Waiting for ${children.length} delegated follow-ups on the original request.` : null;
  for (const stream of streams) {
    stream.write(`event: state\ndata: ${state}\n\n`);
    stream.write(`event: recovery\ndata: ${JSON.stringify({ RecoveryResult: recoveryResult, Events: [] })}\n\n`);
  }
}
function reset(mode = 'completed', provider = 'netclaw') {
  selectedProvider = provider === 'openai' ? 1 : 0;
  activeConversation = conversation; starts = startAttempts = 0; loseStartResponse = false; startRequests.clear(); connectionMode = 'verified';
  generalChats.clear(); generalChats.set(conversation, generalRow()); streamOpens = sends = recoveries = 0;
  events = []; state = ['processing', 'quiet'].includes(mode) ? 1 : mode === 'approval' ? 2 : mode === 'archived' ? 4 : mode === 'recovery' ? 3 : 0;
  recoveryResult = null; continuation = null; backgroundReports = []; canReplyToScheduledParent = false;
  event('created', 'Conversation created.');
  if (mode === 'empty') return;
  event('operator', 'Investigate the Helpdesk integration and explain the result.', { CreatedByUserId: actor, ClientMessageId: crypto.randomUUID() });
  if (mode === 'scheduled' || mode === 'interrupted-report') {
    const message = events.at(-1).ClientMessageId;
    continuation = { OperatorMessageId: message, TurnNumber: 1, TurnOutcome: 'completed', QuietEnd: false,
      OpenChildRunIds: [], ScheduledReports: [{ Id: 'stability', Recurring: false, DueAtUtc: '2026-11-25T10:45:00Z' }] };
    event('assistant', 'Would you like details?');
    event('turn_completed', 'Native turn completed.', { MetadataJson: JSON.stringify(continuation) });
    state = mode === 'scheduled' ? 6 : 3;
    canReplyToScheduledParent = true;
    if (mode === 'interrupted-report') {
      continuation = { ...continuation, ScheduledWorkUnconfirmed: true,
        ScheduledReports: continuation.ScheduledReports.map(report => ({ ...report, Unconfirmed: true })) };
      event('scheduled_observation_ended', 'The original observation was interrupted.', { MetadataJson: JSON.stringify(continuation) });
    }
    return;
  }
  if (mode === 'agents') {
    for (const [id, name, lifecycle] of [['run-a', 'Review queue', 'running'], ['run-b', 'Review queue', 'failed'], ['run-c', 'Trace mail', 'completed'], ['run-a', 'Review queue', 'running']]) {
      const callId = `poll-${events.length}`;
      const metadata = { DisplayName: 'check_agent_run', ToolKind: 'core', Outcome: 'running',
        Details: { Version: 2, ToolName: 'check_agent_run', Arguments: JSON.stringify({ run_id: id }) } };
      event('tool_call', 'Check run', { CallId: callId, MetadataJson: JSON.stringify(metadata) });
      event('tool_result', 'Result received', { CallId: callId, MetadataJson: JSON.stringify({ ...metadata, Outcome: 'completed',
        Child: { RunId: id, Name: name, State: lifecycle, Summary: `Synthetic ${lifecycle} observation` },
        Details: { Version: 2, ToolName: 'check_agent_run', Result: JSON.stringify({ run_id: id, state: lifecycle }) } }) });
    }
    return;
  }
  for (let i = 0; i < 14; i++) {
    const metadata = { DisplayName: i === 12 ? 'terminal_execute_12_with_a_long_tool_identifier_that_must_wrap_inside_the_activity_panel'
      : `terminal_execute_${i}`, ToolKind: 'mcp', ProviderName: 'Example Provider', Outcome: 'running' };
    if (mode === 'payloads' && i < 2) {
      Object.assign(metadata, { DisplayName: i === 0 ? 'example-skill' : 'Discover tools', ToolKind: i === 0 ? 'skill' : 'discovery', ProviderName: null,
        Details: { Version: 2, ToolName: i === 0 ? 'skill_load' : 'search_tools', SourceTimestampUtc: '2026-11-03T08:00:00Z',
          Arguments: i === 0 ? tracePayloads.skillArguments : tracePayloads.discoveryArguments } });
    }
    event('tool_call', 'tool: started' , { CallId: `call-${i}`, MetadataJson: JSON.stringify(metadata) });
    if (mode !== 'processing' || i < 13) event('tool_result', 'tool: finished', { CallId: `call-${i}`,
      MetadataJson: JSON.stringify({ ...metadata, Outcome: mode === 'failed' && i === 13 ? 'failed' : 'completed', DurationMs: 1851,
        ...(mode === 'payloads' && i < 2 ? { Details: { Version: 2, ToolName: metadata.Details.ToolName, SourceTimestampUtc: '2026-11-03T08:00:01Z', Result: i === 0 ? tracePayloads.skillResult : tracePayloads.discoveryResult } } : {}) }) });
  }
  if (mode === 'approval') event('approval_request', 'Allow this tool operation?', { CallId: 'approval-1', OptionsJson: JSON.stringify([{ Key: 'approve_once', Label: 'Allow once' }, { Key: 'deny', Label: 'Deny' }]) });
  if (mode === 'quiet') {
    recoveryResult = 'Waiting for NetClaw with no recent model or tool output. RatelDesk keeps observing the original request. An available connection does not prove completion.';
    event('observation_waiting', recoveryResult);
  }
  if (['children', 'children-failed', 'children-quiet'].includes(mode)) {
    if (mode === 'children') event('assistant', 'First parent reply; delegated follow-ups are pending.');
    completeChildTurn(1, ['synthetic-child-a', 'synthetic-child-b'], mode === 'children-failed' ? 'failed' : 'completed', mode === 'children-quiet');
  } else if (!['processing', 'quiet', 'approval', 'recovery'].includes(mode)) {
    event('assistant', mode === 'tables' ? tableReply : 'The integration is responding normally.\n\n• Ticket context reached the harness.\n• Tool activity was recorded safely.\n\nNo production changes were made.');
    event('turn_completed', 'Turn completed.');
  }
}
reset();
function connectionStatus(organizationId, selected) {
  const now = new Date().toISOString();
  if (selectedProvider === 1) return { organizationId, enabled: true, source: 'openai-agents', revision: 1,
    observedAtUtc: now, sessions: [], profile: profiles[1], setupUrl: '/admin/integration?tab=ai-providers' };
  return { organizationId, enabled: true, endpoint: 'https://netclaw.example.test', source: 'database', revision: 3,
    lastTestedAtUtc: now, lastTestSucceeded: true, observedAtUtc: connectionMode === 'stale' ? new Date(Date.now() - 120000).toISOString() : now,
    observationAvailable: true, setupUrl: '/admin/automation/integration/netclaw',
    sessions: ['connected', 'stale'].includes(connectionMode) && organizationId === 'org'
      ? [{ conversationId: selected || activeConversation, sessionId: 'signalr/synthetic-session', state: 1, authenticatedAtUtc: now, lastActivityUtc: now }] : [] };
}
http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1');
  let chatPath = url.pathname;
  const reply = value => { res.setHeader('Content-Type', 'application/json'); res.end(JSON.stringify(value)); };
  if (url.pathname === '/fixture/trace-payloads') return reply(tracePayloads);
  if (url.pathname === '/fixture/table-payloads') return reply({ diskTable, emptyTable, tableReply });
  if (url.pathname === '/fixture/chat-counts') return reply({ streamOpens, sends, recoveries, starts, startAttempts });
  if (url.pathname === '/fixture/release-start') { for (const release of heldStarts.splice(0)) release(); return reply({ ok: true }); }
  if (url.pathname === '/fixture/connection') { connectionMode = url.searchParams.get('mode') || 'verified'; return reply({ mode: connectionMode }); }
  if (url.pathname.endsWith('/chat/connection')) return reply(connectionStatus('org', url.searchParams.get('conversationId')));
  if (['/api/v1/ai/chat/organizations/search', '/api/v1/ai/ops/organizations/search', '/api/v1/admin/directories/organizations/search'].includes(url.pathname)) {
    return reply(organizationLookupPage(url, [{ id: 'org', name: 'Synthetic organization' }, { id: 'org-b', name: 'Other synthetic organization' },
      ...Array.from({length: 105}, (_, i) => ({id: `late-${i}`, name: `Zulu synthetic ${String(i).padStart(3, '0')}`}))]));
  }
  if (url.pathname === '/api/v1/ai/chat/organizations' || url.pathname === '/api/v1/ai/ops/organizations') return reply([{ id: 'org', name: 'Synthetic organization' }, { id: 'org-b', name: 'Other synthetic organization' }]);
  if (url.pathname === '/api/v1/ai/ops/prompts') return reply([]);
  if (url.pathname === '/api/v1/ai/ops/investigations') return reply([investigation()]);
  if (url.pathname === `/api/v1/ai/ops/investigations/${conversation}`) return reply(investigation());
  if (url.pathname === `/api/v1/ai/ops/investigations/${conversation}/archive`) { state = 4; for (const stream of streams) stream.write('event: state\ndata: 4\n\n'); return reply({}); }
  const orgRoute = url.pathname.match(/^\/api\/v1\/ai\/chat\/organizations\/([^/]+)(.*)$/);
  if (orgRoute) {
    const [, org, suffix] = orgRoute;
    if (suffix === '/capabilities') return reply({ enabled: true, canWrite: true, setupUrl: '/admin/integration?tab=ai-providers', ...capabilityFields() });
    if (suffix === '/connection') return reply(connectionStatus(org, url.searchParams.get('conversationId')));
    if (suffix.startsWith('/conversations/')) {
      const row = generalChats.get(suffix.split('/')[2]);
      if (!row || row.organizationId !== org) { res.statusCode = 404; return reply({}); }
      return reply({ ...row, state });
    }
    if (suffix === '/history') return reply([...generalChats.values()].filter(x => x.organizationId === org && x.title.toLowerCase().includes((url.searchParams.get('q') || '').toLowerCase()) && (url.searchParams.get('archived') !== 'false' || state !== 4)).slice(Number(url.searchParams.get('skip') || 0), Number(url.searchParams.get('skip') || 0) + 50).map(x => ({ ...x, state, createdByUserId: actor, lastActivityUtc: new Date().toISOString() })));
    if (suffix === '/new') {
      let body = ''; for await (const part of req) body += part;
      const request = JSON.parse(body); const row = generalRow(request.conversationId, org, request.title); generalChats.set(row.conversationId, row); return reply(row);
    }
    if (suffix === '/start') {
      let body = ''; for await (const part of req) body += part;
      const request = JSON.parse(body); startAttempts++;
      if (startRequests.has(request.conversationId)) {
        if (startRequests.get(request.conversationId) !== body) { res.statusCode = 409; return reply({}); }
        return reply(generalChats.get(request.conversationId));
      }
      starts++; sends++; activeConversation = request.conversationId; events = []; state = 0;
      const normalized = request.text.trim().replace(/\s+/g, ' ');
      const row = generalRow(request.conversationId, org, [...normalized].slice(0, 80).join('') + ([...normalized].length > 80 ? '…' : ''));
      generalChats.set(row.conversationId, row); startRequests.set(row.conversationId, body);
      event('created', 'Organization conversation started.');
      event('operator', request.text, { CreatedByUserId: actor, ClientMessageId: request.clientMessageId });
      event('assistant', 'Synthetic first reply.'); event('turn_completed', 'Turn completed.');
      if (holdStartResponse) { holdStartResponse = false; await new Promise(resolve => heldStarts.push(resolve)); if (res.destroyed) return; }
      if (loseStartResponse) { loseStartResponse = false; req.socket.destroy(); return; }
      return reply(row);
    }
    if (suffix === '/archive' || suffix === '/abandon') { state = 4; event('archived', 'Archived synthetic conversation.'); for (const stream of streams) stream.write('event: state\ndata: 4\n\n'); return reply({}); }
    chatPath = `/chat${suffix}`;
    if (suffix === '') return reply({ conversationId: url.searchParams.get('conversationId'), state, lastSequence: events.length, events, recoveryResult, continuation, backgroundReports, canReplyToScheduledParent, ...providerFields() });
  }
  if (chatPath.endsWith('/chat/reconcile')) {
    recoveries++;
    for (const stream of streams) stream.write(`event: recovery\ndata: ${JSON.stringify({ ConversationId: conversation, State: state, LastSequence: events.length, Events: [], RecoveryLastAttemptUtc: new Date().toISOString(), RecoveryResult: 'Admission confirmed; outcome unknown. Saved history does not provide an exact-message terminal outcome. No message was resent.' })}\n\n`);
    return reply({});
  }
  if (chatPath.includes('/chat/interactions/')) {
    event('approval_response', 'approve_once', { CallId: 'approval-1' }); state = 1;
    for (const stream of streams) stream.write('event: state\ndata: 1\n\n'); return reply({});
  }
  if (url.pathname === '/fixture/netclaw') {
    netclawTableReview = url.searchParams.get('tables') === 'true';
    const requestedMode = url.searchParams.get('mode');
    if (['first-run', 'legacy', 'connected', 'uncertain'].includes(requestedMode)) {
      netclawPresentationMode = requestedMode;
      netclawPairResponseStatuses = [];
    }
    return reply({ mode: netclawPresentationMode, pairResponseStatuses: [...netclawPairResponseStatuses] });
  }
  if (url.pathname === '/fixture/reset') {
    reset(url.searchParams.get('mode'), url.searchParams.get('provider'));
    loseStartResponse = url.searchParams.get('loseStartResponse') === 'true';
    holdStartResponse = url.searchParams.get('holdStartResponse') === 'true';
    codexConfigured = url.searchParams.get('codex') === 'true';
    codexConnection = undefined;
    return reply({ ok: true });
  }
  if (url.pathname === '/fixture/codex-complete' && codexConnection) {
    codexConnection = { id: codexFixtureId, state: 1, organizationId: 'org', accountLabel: 'operator@example.test', plan: 'pro' };
    return reply({ ok: true });
  }
  if (url.pathname === '/fixture/draft') {
    const table = url.searchParams.get('table');
    const text = table === 'partial' ? '| Host | Total | Free | Sample time (UTC) |\n| :--- | ---:' : table === 'complete' ? tableReply : 'Streaming response';
    for (const stream of streams) stream.write(`event: text-delta\ndata: ${JSON.stringify({ ConversationId: conversation, Text: text, AfterSequence: events.length })}\n\n`);
    return reply({ ok: true });
  }
  if (url.pathname === '/fixture/complete') {
    event('assistant', url.searchParams.get('table') === 'true' ? tableReply : 'Canonical response'); event('turn_completed', 'Turn completed.'); state = 0;
    for (const stream of streams) stream.write('event: state\ndata: 0\n\n');
    return reply({ ok: true });
  }
  if (url.pathname === '/fixture/child-followup') {
    const final = url.searchParams.get('final') === 'true';
    event('assistant', 'Repeated valid delegated report.');
    completeChildTurn(final ? 3 : 2, final ? [] : ['synthetic-child-b']);
    return reply({ ok: true });
  }
  if (url.pathname === '/fixture/replay') {
    for (const stream of streams) for (const item of events)
      stream.write(`id: ${item.Sequence}\nevent: chat\ndata: ${JSON.stringify(item)}\n\n`);
    return reply({ ok: true });
  }
  if (url.pathname.endsWith('/system/token')) {
    const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
    return reply({ token: `${encode({ alg: 'none' })}.${encode({ sub: actor, auth_mode: 'development', preferred_username: 'UX Test Operator', roles: ['HelpdeskAdmin', 'Incident.User'], exp: Math.floor(Date.now()/1000)+3600 })}.fixture` });
  }
  if (url.pathname === '/api/v1/auth/me') return reply({
    isAuthenticated: true, name: 'UX Test Operator', email: 'UX Test Operator', userId: actor,
    primaryOrganizationId: null, primaryOrganizationName: null, customerId: null,
    isHelpdeskAdmin: true, roleBundles: ['HelpdeskAdmin', 'Incident.User'], permissions: ['HelpdeskAdmin', 'Incident.User'],
    allowedOrganizationIds: [], managedOrganizationIds: [], scopedPermissionGrants: []
  });
  if (url.pathname === '/api/v1/organizations' && codexConfigured)
    return reply([{ id: 'org', name: 'Synthetic organization', isEnabled: true }]);
  if (url.pathname === '/api/v1/branding') return reply({ applicationName: 'RatelDesk', faviconUrl: '/favicon.ico' });
  if (url.pathname === '/api/v1/admin/ai-providers') return reply(profiles);
  if (url.pathname === '/api/v1/admin/ai-providers/setup-options')
    return reply({ keyReferences: ['fixture'], mcpResources: ['https://mcp.example.test/mcp'],
      skillReferences: ['fixture-bundle-v1'], defaultManagedByDeployment: false, codexDeviceConfigured: codexConfigured });
  if (url.pathname === `${codexSetup}/runtime`) return reply({ version: '0.170.0' });
  if (url.pathname === `${codexSetup}/connections`) {
    if (req.method === 'GET') {
      return reply(codexConnection?.organizationId === url.searchParams.get('organizationId') ? [codexConnection] : []);
    }
    codexConnection = {
      id: codexFixtureId, state: 0, organizationId: 'org', expiresAtUtc: new Date(Date.now() + 120000).toISOString(),
      verificationUrl: 'https://auth.openai.com/codex/device', userCode: 'TEST-4410'
    };
    return reply(codexConnection);
  }
  if (url.pathname === `${codexSetup}/connections/${codexFixtureId}`) {
    if (req.method === 'DELETE') {
      codexConnection = { id: codexFixtureId, state: codexConnection.state === 0 ? 2 : 5, organizationId: 'org' };
    }
    return reply(codexConnection);
  }
  if (url.pathname === `${codexSetup}/connections/${codexFixtureId}/models`)
    return reply({ fetchedAtUtc: new Date().toISOString(), models: [{ id: 'fixture-plan-model', name: 'Fixture plan model', reasoningEfforts: ['medium'] }] });
  if (req.method === 'POST' && /^\/api\/v1\/admin\/ai-providers\/openai\/[^/]+\/models$/.test(url.pathname))
    return reply({ fetchedAtUtc: new Date().toISOString(), models: [{ id: 'fixture-model', name: 'Fixture model', reasoningEfforts: [] }] });
  if (url.pathname === '/api/v1/admin/ai-providers/read-operations')
    return reply([{ key: 'helpdesk_incidents.get', name: 'Get', family: 'Incidents', effect: 'read' }]);
  if (url.pathname === `/api/v1/admin/ai-providers/openai/${profiles[1].id}`)
    return reply({ profile: profiles[1], settings: { name: profiles[1].name, enabled: true, organizationId: 'org',
      model: 'fixture-model', keyReference: 'fixture', mcpResource: 'https://mcp.example.test/mcp',
      readOperations: ['helpdesk_incidents.get'], approveInternalWorklogs: true, environment: 1,
      environmentTemplateId: 'fixture-template', skillBundle: 'fixture-bundle-v1',
      concurrentSessions: 4, observationMinutes: 30, subagentLimit: 4 } });
  if (url.pathname.endsWith('/artifacts')) return reply([]);
  if (req.method === 'GET' && url.pathname === '/api/v1/admin/netclaw') {
    const connected = netclawPresentationMode === 'connected';
    const verificationFailed = netclawPresentationMode === 'uncertain-saved';
    return reply({
      providerKey: 'Netclaw', enabled: connected || verificationFailed, runtimeSupported: true, runtimeIssue: null,
      instance: 'dev', endpoint: connected || verificationFailed ? 'http://192.168.1.20:5199/hub/session' : null,
      daemonAddress: connected || verificationFailed ? 'http://192.168.1.20:5199' : null, allowPrivateHttp: false,
      idleMinutes: 15, connectionCapacity: 25, turnInactivityTimeout: '00:05:00',
      activityHeartbeatInterval: '00:00:15', updatedAtUtc: null,
      lastAppliedAtUtc: connected || verificationFailed ? '2026-09-28T08:00:00Z' : null,
      lastTestedAtUtc: connected ? '2026-09-28T08:05:00Z' : null,
      lastTestSucceeded: connected ? true : verificationFailed ? false : null,
      revision: connected || verificationFailed ? 7 : 6, source: 'database', managedByDeployment: false,
      hasDeviceToken: connected || verificationFailed, secretUnavailable: false,
      secretState: connected || verificationFailed ? 'configured' : 'not-configured',
      sourceKey: null, profileFingerprint: 'fixture-profile'
    });
  }
  if (req.method === 'GET' && url.pathname === '/api/v1/admin/netclaw/legacy-sessions/unbound') return reply(netclawTableReview ? Array.from({ length: 35 }, (_, i) => ({ conversationId: `79000000-0000-4000-8000-${String(i + 1).padStart(12, '0')}`, organizationId: 'org', ticketId: `synthetic-ticket-${i}`, ticketType: 'incident', lastActivityUtc: '2026-11-05T07:00:00Z' })) : []);
  if (req.method === 'POST' && url.pathname === '/api/v1/admin/netclaw/pair-and-save') {
    if (netclawPresentationMode === 'legacy') {
      netclawPresentationMode = 'legacy-reviewed';
      res.statusCode = 409;
      netclawPairResponseStatuses.push(res.statusCode);
      return reply({
        code: 'legacy_ownership_confirmation_required',
        message: 'Fixture-only untrusted detail must not be rendered.',
        canonicalEndpoint: 'http://192.168.1.20:5199/hub/session',
        daemonAddress: 'http://192.168.1.20:5199',
        legacyConversationCount: 2,
        legacyOwnershipReviewToken: 'fixture-ownership-review-token'
      });
    }
    if (netclawPresentationMode === 'uncertain') {
      netclawPresentationMode = 'uncertain-saved';
      res.statusCode = 502;
      netclawPairResponseStatuses.push(res.statusCode);
      return reply({ code: 'pairing_saved_verification_uncertain', message: 'Fixture-only untrusted detail must not be rendered.' });
    }
    netclawPresentationMode = 'connected';
    netclawPairResponseStatuses.push(res.statusCode);
    return reply({
      providerKey: 'Netclaw', enabled: true, runtimeSupported: true, instance: 'dev',
      endpoint: 'http://192.168.1.20:5199/hub/session', daemonAddress: 'http://192.168.1.20:5199',
      idleMinutes: 15, connectionCapacity: 25, turnInactivityTimeout: '00:05:00', activityHeartbeatInterval: '00:00:15',
      lastAppliedAtUtc: '2026-09-28T08:00:00Z', lastTestedAtUtc: '2026-09-28T08:05:00Z',
      lastTestSucceeded: true, revision: 7, source: 'database', managedByDeployment: false,
      hasDeviceToken: true, secretUnavailable: false, secretState: 'configured', profileFingerprint: 'fixture-profile'
    });
  }
  if (req.method === 'POST' && url.pathname === '/api/v1/admin/netclaw/test') {
    netclawPresentationMode = 'connected';
    return reply({ success: true, statusCode: 200, message: 'Authenticated SignalR verified.', sessionProtocol: 'SignalR', probes: netclawTableReview ? Array.from({ length: 35 }, (_, i) => ({ probeName: `Synthetic probe ${i}`, success: i !== 0, statusCode: i === 0 ? 503 : 200, message: 'Synthetic diagnostics only; no daemon contacted', checkedAtUtc: '2026-11-05T07:00:00Z' })) : [] });
  }
  if (chatPath.endsWith('/chat/stream')) {
    streamOpens++;
    res.writeHead(200, { 'Content-Type': 'text/event-stream' });
    for (const item of events.filter(x => x.Sequence > Number(url.searchParams.get('cursor') ?? 0))) res.write(`id: ${item.Sequence}\nevent: chat\ndata: ${JSON.stringify(item)}\n\n`);
    res.write(`event: state\ndata: ${state}\n\n`);
    streams.add(res); req.on('close', () => streams.delete(res)); return;
  }
  if (url.pathname.endsWith('/chat-capabilities')) return reply({ enabled: true, reason: null, ...capabilityFields() });
  if (url.pathname.endsWith('/chat/history')) return reply([{ conversationId: conversation, state, lastActivityUtc: new Date().toISOString(), createdByUserId: actor }]);
  if (chatPath.endsWith('/chat/stop-waiting')) {
    state = 3; event('delivery_unknown', 'Operator stopped waiting locally.');
    for (const stream of streams) stream.write('event: state\ndata: 3\n\n');
    return reply({ accepted: true });
  }
  if (chatPath.endsWith('/chat/messages')) {
    sends++;
    let body = ''; for await (const part of req) body += part;
    const message = JSON.parse(body);
    if (state === 6 && continuation?.TurnOutcome === 'completed') {
      backgroundReports = [{ ParentStartedAtUtc: null, Parent: continuation }];
      continuation = null; canReplyToScheduledParent = false;
    } else if (state === 3 && canReplyToScheduledParent) {
      canReplyToScheduledParent = false; continuation = null;
    } else if (state !== 0) { res.statusCode = 409; return reply({ error: 'busy' }); }
    state = 1; event('operator', message.text, { ClientMessageId: message.clientMessageId, CreatedByUserId: actor });
    for (const stream of streams) stream.write('event: state\ndata: 1\n\n');
    return reply({ accepted: true });
  }
  if (chatPath.endsWith('/chat')) return reply({ conversationId: conversation, state, lastSequence: events.length, events, recoveryResult, continuation, backgroundReports, canReplyToScheduledParent, ...providerFields() });
  if (/^\/api\/v1\/(incidents|requests|changes)\/ux-chat$/.test(url.pathname)) return reply({ id: 'ux-chat', subject: 'AiAssistant UX fixture', title: 'Synthetic assistant review', trackingId: 'UX-799', state: 0, priority: 1, categoryIds: [] });
  if (url.pathname.endsWith('/count')) return reply(0);
  if (url.pathname.includes('summary')) return reply({});
  if (url.pathname.includes('/stream')) { res.writeHead(200, { 'Content-Type': 'text/event-stream' }); return res.end(); }
  return reply([]);
}).listen(18299, '127.0.0.1', () => console.log('UX fixture API on loopback :18299'));
